using IntercomServer.ChatGpt;
using IntercomServer.Utils;
using MQTTnet;
using Serilog;

namespace IntercomServer;

internal class StateManager
{
    private static readonly ILogger Logger = Log.ForContext<StateManager>();

    // Under the lock: every write of the call state, _callingDevice, _ringing and _inCall, so
    // that TakesPartInCall reads it whole from any thread.
    private readonly Lock _callState = new();
    private Device? _callingDevice;
    private readonly List<Device> _ringing = [];
    private IDisposable? _callingAlarm;
    private readonly List<Device> _inCall = [];
    private readonly DeviceManager _devices;
    private readonly AlarmManager _alarmManager;
    private readonly IMqttClient _client;
    private readonly PlaybackManager _playbackManager;
    private readonly ConversationManager _conversation;
    private readonly AudioEndpointResolver _audioEndpointResolver;
    private readonly ServerLock _serverLock;
    private CancellationTokenSource? _ringingPlayback;

    public bool IsAutoAccept { get; set; }

    public StateManager(
        DeviceManager devices,
        AlarmManager alarmManager,
        IMqttClient client,
        PlaybackManager playbackManager,
        ConversationManager conversation,
        AudioEndpointResolver audioEndpointResolver,
        ServerLock serverLock
    )
    {
        _devices = devices;
        _alarmManager = alarmManager;
        _client = client;
        _playbackManager = playbackManager;
        _conversation = conversation;
        _audioEndpointResolver = audioEndpointResolver;
        _serverLock = serverLock;

        // When a conversation ends (hang-up, model goodbye, error, disconnect), reset the
        // device that was chatting.
        _conversation.SessionEnded += async (_, device) => await CleanupChat(device);
    }

    /// <summary>Whether <paramref name="device"/> is calling, ringing or in a call. Safe to call from any thread.</summary>
    public bool TakesPartInCall(Device device)
    {
        lock (_callState)
            return _callingDevice == device || _ringing.Contains(device) || _inCall.Contains(device);
    }

    // A device whose retained configuration or state is cleared has been removed from the server.
    // The MQTT handler awaits this under its lock, like every other message's call-state work,
    // so a click that comes in behind the removal finds the device already out of the call.
    public Task HandleDeviceRemoved(Device device) => DropAsync(device);

    // A device that has gone offline (typically surfaced by its retained last-will state
    // message, "online": false) can no longer hang up from its own button, so it drops out.
    public async Task HandleDeviceState(Device device)
    {
        if (device.State?.Online == false)
            await DropAsync(device);
    }

    // A device announces it is ready right after (re)booting. Whatever it took part in before the
    // reboot is lost to it, and it will never send the click that ends it, so it drops out.
    public Task HandleDeviceReady(Device device) => DropAsync(device);

    // A device that is removed, goes offline or reboots drops out of everything it took part in:
    // its conversation is stopped, it is rung no more, a call it placed stops ringing the others,
    // and it leaves the call it is in. It is sent nothing itself: it is gone, or has just booted.
    private async Task DropAsync(Device device)
    {
        await StopChat(device);

        lock (_callState)
            _ringing.Remove(device);

        if (_callingDevice == device)
        {
            Logger.Information(
                "Device {Device} dropped out while its call rang, so the call was cancelled",
                device.DeviceId
            );

            _callingAlarm?.Dispose();
            _callingAlarm = null;

            await ClearRing();
        }

        await LeaveCall(device);
    }

    private async Task StopChat(Device device)
    {
        if (!_conversation.IsChatting(device))
            return;

        try
        {
            await _conversation.EndAsync(device);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to end ChatGPT conversation");
        }
    }

    public async Task HandleDeviceAction(Device device, DeviceAction action)
    {
        // A device without a microphone takes no part in a call or a conversation, so its button
        // changes neither: it places, joins, accepts and rejects no call, and leaves a ringing
        // call's alarm set.
        if (!device.HasMicrophone)
        {
            Logger.Information(
                "Device {Device} has no microphone, so its {DeviceAction} does nothing",
                device.DeviceId,
                action
            );
            return;
        }

        _callingAlarm?.Dispose();
        _callingAlarm = null;

        // A device that is in a ChatGPT conversation uses its button only to control that
        // conversation: a click hangs up. While chatting it is excluded from incoming
        // calls (see RequestCall), but other devices are unaffected — they can still call
        // each other and start their own conversations.
        if (_conversation.IsChatting(device))
        {
            if (action == DeviceAction.Click)
                await _conversation.EndAsync(device);
            return;
        }

        switch (action)
        {
            case DeviceAction.Click:
                if (_inCall.Contains(device))
                    await EndCall();
                else if (_inCall.Count > 0)
                    await JoinCall(device);
                else if (_callingDevice == null)
                    await RequestCall(device);
                else if (_callingDevice == device)
                    await CancelCall();
                else
                    await AcceptCall(device);
                break;

            case DeviceAction.LongClick:
                if (_callingDevice != null)
                    await RejectCall();
                else if (_inCall.Count == 0)
                    await StartChat(device);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(action), action, null);
        }
    }

    private async Task StartChat(Device device)
    {
        Logger.Information("Device {Device} started a ChatGPT conversation", device.DeviceId);

        Conversation? conversation = null;

        try
        {
            // Route the device's audio to/from the server, then open the conversation. It is
            // opened before the device records, so it keeps the microphone from its first packet
            // while the session starts.
            await device.AddEndpoint(_client, _audioEndpointResolver.Endpoint);
            await device.SetGreenLed(_client, Constants.LedOn);
            conversation = _conversation.Open(device);
            await device.SetRecording(_client, true);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to start ChatGPT conversation for device {Device}", device.DeviceId);

            if (conversation != null)
                _conversation.Discard(conversation);
            conversation = null;
        }

        // A conversation that did not open has no session to start, and nothing will raise
        // SessionEnded, so the device control is undone here.
        if (conversation == null)
        {
            await CleanupChat(device);
            return;
        }

        // OpenAI takes a second or more to start the session, so the start runs off the MQTT
        // handler, which goes on to every device's next message. A click that hangs up meanwhile
        // ends the conversation through End(), and CleanupChat runs via the SessionEnded handler.
        _ = Task.Run(() => StartSessionAsync(device, conversation));
    }

    // Starts the session of a conversation StartChat opened, off the MQTT handler. A start that
    // fails, or runs past its time limit, is undone under the server's lock, and resets the device
    // only while the conversation is still the device's own. Once a hang-up has ended it, the
    // hang-up has reset the device, which may since have started another conversation that a reset
    // would break.
    private async Task StartSessionAsync(Device device, Conversation conversation)
    {
        if (await _conversation.StartAsync(conversation))
            return;

        try
        {
            using (await _serverLock.EnterAsync())
            {
                if (_conversation.Discard(conversation))
                    await CleanupChat(device);
                else
                    Logger.Information(
                        "The ChatGPT conversation of device {Device} whose start failed had already ended, so the device was left as it is",
                        device.DeviceId
                    );
            }
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to undo the failed start of the ChatGPT conversation of device {Device}", device.DeviceId);
        }
    }

    private async Task CleanupChat(Device device)
    {
        try
        {
            await device.RemoveEndpoint(_client, _audioEndpointResolver.Endpoint);
            await device.SetRecording(_client, false);
            await device.SetGreenLed(_client, Constants.LedOff);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to reset device {Device} after ChatGPT", device.DeviceId);
        }
    }

    private async Task RequestCall(Device device)
    {
        Logger.Information("Device {Device} requested a call", device.DeviceId);

        // A device that is in a ChatGPT conversation is busy and is not rung.
        lock (_callState)
        {
            _ringing.Clear();
            _ringing.AddRange(
                _devices.GetAllCallCapable().Where(p => p != device && !_conversation.IsChatting(p))
            );
        }

        if (_ringing.Count == 0)
        {
            await device.SetRedLed(_client, Constants.CallNotPossibleAction);
            return;
        }

        lock (_callState)
            _callingDevice = device;

        if (IsAutoAccept)
        {
            foreach (var ringing in _ringing.ToList())
            {
                if (_inCall.Count > 0)
                    await JoinCall(ringing);
                else
                    await AcceptCall(ringing);
            }
            return;
        }

        await device.SetRedLed(_client, Constants.CallingCallerAction);

        foreach (var item in _ringing)
        {
            await item.SetRedLed(_client, Constants.CallingCalledAction);
        }

        _ringingPlayback = new CancellationTokenSource();
        _playbackManager.StartPlayback(
            _ringing,
            Constants.AudioFiles.Ring,
            new PlaybackConfiguration(true),
            _ringingPlayback.Token
        );

        _callingAlarm = _alarmManager.SetAlarm(Constants.AttemptCallDuration, CancelCall);
    }

    private async Task CancelCall()
    {
        Logger.Information("Call was cancelled");

        if (_callingDevice == null)
            return;

        await _callingDevice.SetRedLed(_client, Constants.LedOff);

        await ClearRing();
    }

    // Turns off the red LED of each device the call rings, and stops the ring.
    private async Task ClearRing()
    {
        foreach (var item in _ringing)
        {
            await item.SetRedLed(_client, Constants.LedOff);
        }

        StopRinging();
    }

    private async Task AcceptCall(Device device)
    {
        Logger.Information("Device {Device} accepted the call", device.DeviceId);

        if (_callingDevice == null)
            return;

        await _callingDevice.SetRedLed(_client, Constants.LedOff);

        foreach (var item in _ringing)
        {
            await item.SetRedLed(_client, Constants.LedOff);
        }

        await JoinCall(_callingDevice);
        await JoinCall(device);

        StopRinging();
    }

    private void StopRinging()
    {
        lock (_callState)
        {
            _callingDevice = null;
            _ringing.Clear();
        }

        if (_ringingPlayback != null)
        {
            _ringingPlayback.Cancel();
            _ringingPlayback = null;
        }
    }

    private async Task JoinCall(Device device)
    {
        Logger.Information("Device {Device} joined the call", device.DeviceId);

        // Whenever someone joins the call, they need to subscribe to all other
        // devices' streams, and all other devices need to subscribe to the new
        // ones.

        foreach (var item in _inCall)
        {
            await item.AddEndpoint(_client, device.Configuration!.Endpoint!);
            await device.AddEndpoint(_client, item.Configuration!.Endpoint!);
        }

        await device.SetGreenLed(_client, Constants.LedOn);
        await device.SetRecording(_client, true);

        lock (_callState)
            _inCall.Add(device);
    }

    private async Task LeaveCall(Device device)
    {
        Logger.Information("Device {Device} left the call", device.DeviceId);

        if (!_inCall.Contains(device))
            return;

        foreach (var item in _inCall.Where(p => p != device))
        {
            await item.RemoveEndpoint(_client, device.Configuration!.Endpoint!);
        }

        lock (_callState)
            _inCall.Remove(device);
    }

    private async Task RejectCall()
    {
        Logger.Information("Call was rejected");

        if (_callingDevice == null)
            return;

        var callingDevice = _callingDevice;

        await CancelCall();

        await callingDevice.SetRedLed(_client, Constants.CallRejectedAction);

        _playbackManager.StartPlayback([callingDevice], Constants.AudioFiles.Rejected);
    }

    private async Task EndCall()
    {
        Logger.Information("Call was ended");

        foreach (var item in _inCall)
        {
            await item.SetGreenLed(_client, Constants.LedOff);
            await item.SetRecording(_client, false);

            foreach (var other in _inCall.Where(p => item != p))
            {
                await item.RemoveEndpoint(_client, other.Configuration!.Endpoint!);
            }
        }

        lock (_callState)
            _inCall.Clear();
    }
}
