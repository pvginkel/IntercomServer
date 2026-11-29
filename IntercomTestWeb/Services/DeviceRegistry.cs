using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using IntercomServer.Utils;
using IntercomTestWeb.Models;

namespace IntercomTestWeb.Services;

// Live set of real (non-simulated) devices discovered on the MQTT bus, tracking the last
// configuration and state seen per device id. This is the web equivalent of MainWindow's
// RealDeviceControl list + _deviceStates dictionary.
public sealed class DeviceRegistry
{
    private sealed class Entry
    {
        public DeviceConfiguration? Config;
        public DeviceState? State;
    }

    private readonly ConcurrentDictionary<string, Entry> _devices =
        new(StringComparer.OrdinalIgnoreCase);

    // Raised on the MQTT client's thread for every state message a device publishes, with the
    // device's id as the registry keeps it; the state is null when the device is removed. Handlers
    // must not block: they hold up every other MQTT message.
    public event Action<string, DeviceState?>? StateChanged;

    public void UpsertConfig(string id, DeviceConfiguration config) =>
        _devices.GetOrAdd(id, _ => new Entry()).Config = config;

    public void UpsertState(string id, DeviceState state)
    {
        _devices.GetOrAdd(id, _ => new Entry()).State = state;
        StateChanged?.Invoke(id, state);
    }

    public void Remove(string id)
    {
        if (_devices.TryRemove(id, out _))
            StateChanged?.Invoke(id, null);
    }

    public bool TryGet(string id, [NotNullWhen(true)] out RealDeviceEntry? device)
    {
        foreach (var (key, entry) in _devices)
        {
            if (string.Equals(key, id, StringComparison.OrdinalIgnoreCase))
            {
                device = new RealDeviceEntry(key, entry.Config, entry.State);
                return true;
            }
        }

        device = null;
        return false;
    }

    public DeviceState? State(string id) => _devices.TryGetValue(id, out var entry) ? entry.State : null;

    public IReadOnlyList<RealDeviceEntry> Snapshot() =>
        _devices
            .Select(kvp => new RealDeviceEntry(kvp.Key, kvp.Value.Config, kvp.Value.State))
            .ToList();
}
