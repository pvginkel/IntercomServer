using MQTTnet.Internal;

namespace IntercomServer;

/// <summary>
/// The lock the server works on its devices and calls under, one piece of work at a time: the
/// MQTT handler holds it for each message, an alarm for its action, and a ChatGPT conversation
/// whose start failed, off the handler, for the reset of its device. It is taken in the order it
/// was asked for.
/// </summary>
internal sealed class ServerLock
{
    private readonly AsyncLock _lock = new();
    private int _waiting;

    /// <summary>
    /// How many wait to take the lock: what a test that holds it waits on to know the server has
    /// taken up the message it sent.
    /// </summary>
    internal int Waiting => Volatile.Read(ref _waiting);

    public async Task<IDisposable> EnterAsync()
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            return await _lock.EnterAsync();
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }
}
