using Android.Content;
using Android.Net;
using LumaLyrics.Infrastructure;

namespace LumaLyrics.Android;

// Register only during an active background operation. Check the authoritative default network
// after signals rather than treating a callback's (possibly outdated) Network as current.
internal sealed class AndroidNetworkChangeMonitor(Context context, AppLog log)
{
    private sealed class Callback(Action signal) : ConnectivityManager.NetworkCallback
    {
        public override void OnAvailable(Network network) => signal();
        public override void OnLost(Network network) => signal();
        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities capabilities) => signal();
    }
    private event Action? PolicyChanged;
    internal void SignalPolicyChanged() => PolicyChanged?.Invoke();

    internal async Task WatchAsync(Action check, CancellationToken token)
    {
        // A one-element signal coalesces callback storms. A lost callback cannot leave
        // a Wi-Fi-only request on mobile indefinitely; registration failure keeps legacy pacing.
        using var changed = new SemaphoreSlim(0, 1);
        void Signal()
        {
            try { changed.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }
        var manager = context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
        using var callback = new Callback(Signal);
        bool registered = false;
        PolicyChanged += Signal;
        try
        {
            try { if (manager != null) { manager.RegisterDefaultNetworkCallback(callback); registered = true; } }
            catch (Java.Lang.RuntimeException e) { log.Warn("AndroidNetwork", "Network callback registration unavailable; using fallback.", e); }
            while (true)
            {
                token.ThrowIfCancellationRequested();
                check();
                await changed.WaitAsync(registered ? TimeSpan.FromSeconds(15) : TimeSpan.FromMilliseconds(1500), token);
            }
        }
        catch (System.OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            PolicyChanged -= Signal;
            if (registered)
            {
                try { manager!.UnregisterNetworkCallback(callback); }
                catch (Java.Lang.RuntimeException e) { log.Warn("AndroidNetwork", "Network callback unregister failed.", e); }
            }
        }
    }
}
