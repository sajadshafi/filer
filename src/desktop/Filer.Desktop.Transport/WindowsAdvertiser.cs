using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Filer.Desktop.Core;

namespace Filer.Desktop.Transport;

/// <summary>Advertises over mDNS with the DNS-SD responder built into Windows.</summary>
[SupportedOSPlatform("windows10.0.18362")]
public sealed class WindowsAdvertiser : IPeerAdvertiser
{
    private const int RequestPending = 9506;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public async Task<IAsyncDisposable> AdvertiseAsync(string deviceName, int port, CancellationToken cancellationToken)
    {
        var registration = new Registration(DnsSd.InstanceLabel(deviceName), checked((ushort)port));
        try
        {
            await registration.RunAsync(DnsServiceRegister, cancellationToken).ConfigureAwait(false);
            return registration;
        }
        catch (Win32Exception)
        {
            registration.Free();
            throw;
        }
    }

    private delegate int Operation(IntPtr request, IntPtr cancel);

    private delegate void Callback(uint status, IntPtr context, IntPtr instance);

    private sealed class Registration : IAsyncDisposable
    {
        private readonly Callback _callback; // Keeps the delegate alive while native code holds it.
        private readonly IntPtr _instance;
        private readonly IntPtr _request; // Native memory, because Windows may read it after the call returns.
        private TaskCompletionSource<uint> _done = new();
        private int _disposed;

        public Registration(string label, ushort port)
        {
            _callback = (status, _, instance) =>
            {
                if (instance != IntPtr.Zero)
                    DnsServiceFreeInstance(instance);
                _done.TrySetResult(status);
            };
            _instance = DnsServiceConstructInstance(
                $"{label}.{DnsSd.ServiceType}.local", $"{Environment.MachineName}.local", IntPtr.Zero, IntPtr.Zero, port, 0, 0,
                1, ["v"], ["1"]);
            if (_instance == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            _request = Marshal.AllocHGlobal(Marshal.SizeOf<RegisterRequest>());
            Marshal.StructureToPtr(new RegisterRequest
            {
                Version = 1,
                Instance = _instance,
                Callback = Marshal.GetFunctionPointerForDelegate(_callback),
            }, _request, fDeleteOld: false);
        }

        public async Task RunAsync(Operation operation, CancellationToken cancellationToken)
        {
            _done = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = operation(_request, IntPtr.Zero);
            if (result != RequestPending)
                throw new Win32Exception(result);
            var status = await _done.Task.WaitAsync(Timeout, cancellationToken).ConfigureAwait(false);
            if (status != 0)
                throw new Win32Exception((int)status);
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            try
            {
                await RunAsync(DnsServiceDeRegister, CancellationToken.None).ConfigureAwait(false);
                Free();
            }
            catch (Exception ex) when (ex is Win32Exception or TimeoutException)
            {
                // Windows withdraws the record when the process exits. A late callback could still arrive, so
                // the native memory is leaked and the delegate is kept alive on purpose.
                GCHandle.Alloc(_callback);
            }
        }

        public void Free()
        {
            DnsServiceFreeInstance(_instance);
            Marshal.FreeHGlobal(_request);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RegisterRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        public IntPtr Instance;
        public IntPtr Callback;
        public IntPtr Context;
        public IntPtr Credentials;
        public int UnicastEnabled;
    }

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr DnsServiceConstructInstance(
        string serviceName, string hostName, IntPtr ip4, IntPtr ip6, ushort port, ushort priority, ushort weight,
        uint propertyCount, string[] keys, string[] values);

    [DllImport("dnsapi.dll")]
    private static extern void DnsServiceFreeInstance(IntPtr instance);

    [DllImport("dnsapi.dll")]
    private static extern int DnsServiceRegister(IntPtr request, IntPtr cancel);

    [DllImport("dnsapi.dll")]
    private static extern int DnsServiceDeRegister(IntPtr request, IntPtr cancel);
}
