using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Filer.Desktop.Core;
using Filer.Desktop.Protocol;

namespace Filer.Desktop.Transport;

/// <summary>
/// The desktop's long-lived P-256 key. Peers pin the key, not the certificate, so the self-signed
/// certificate that TLS needs is simply rebuilt at every start.
/// </summary>
public sealed class ServerIdentity : IDisposable
{
    private ServerIdentity(ECDsa key)
    {
        Fingerprint = KeyFingerprint.OfSpki(key.ExportSubjectPublicKeyInfo());
        var request = new CertificateRequest("CN=Filer", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
        // SChannel cannot use an ephemeral key, so it has to pass through a PFX.
        Certificate = X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
    }

    public byte[] Fingerprint { get; }
    internal X509Certificate2 Certificate { get; }

    public static ServerIdentity CreateEphemeral()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return new ServerIdentity(key);
    }

    /// <summary>
    /// Loads or creates the key: DPAPI-encrypted for the current user on Windows, a 0600 file elsewhere.
    /// </summary>
    public static ServerIdentity LoadOrCreate(string directory)
    {
        PrivateFiles.CreateDirectory(directory);
        var path = Path.Combine(directory, "identity.key");
        using var key = ECDsa.Create();
        if (File.Exists(path))
        {
            key.ImportPkcs8PrivateKey(Unprotect(File.ReadAllBytes(path)), out _);
        }
        else
        {
            key.GenerateKey(ECCurve.NamedCurves.nistP256);
            PrivateFiles.Replace(path, Protect(key.ExportPkcs8PrivateKey()));
        }

        return new ServerIdentity(key);
    }

    public void Dispose() => Certificate.Dispose();

    private static byte[] Protect(byte[] data) =>
        OperatingSystem.IsWindows() ? ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser) : data;

    private static byte[] Unprotect(byte[] data) =>
        OperatingSystem.IsWindows() ? ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser) : data;
}

/// <summary>Stores remembered device names and public-key fingerprints. Nothing in here is secret.</summary>
public sealed class FileTrustedDeviceStore(string directory) : ITrustedDeviceStore
{
    private readonly string _path = Path.Combine(directory, "devices.json");
    private readonly SemaphoreSlim _gate = new(1);

    public async Task<bool> IsTrustedAsync(byte[] fingerprint, CancellationToken cancellationToken) =>
        (await ListAsync(cancellationToken).ConfigureAwait(false)).Any(d => Same(d, fingerprint));

    public Task<IReadOnlyList<PeerDevice>> ListAsync(CancellationToken cancellationToken) =>
        UpdateAsync(null, cancellationToken);

    public Task AddAsync(PeerDevice device, CancellationToken cancellationToken) =>
        UpdateAsync(list => [.. list.Where(d => !Same(d, device.Fingerprint)), device], cancellationToken);

    public Task RemoveAsync(byte[] fingerprint, CancellationToken cancellationToken) =>
        UpdateAsync(list => [.. list.Where(d => !Same(d, fingerprint))], cancellationToken);

    private static bool Same(PeerDevice device, byte[] fingerprint) => device.Fingerprint.AsSpan().SequenceEqual(fingerprint);

    private async Task<IReadOnlyList<PeerDevice>> UpdateAsync(
        Func<IReadOnlyList<PeerDevice>, IReadOnlyList<PeerDevice>>? change, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IReadOnlyList<PeerDevice> devices = File.Exists(_path)
                ? JsonSerializer.Deserialize<List<PeerDevice>>(await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false)) ?? []
                : [];
            if (change is null)
                return devices;
            devices = change(devices);
            PrivateFiles.CreateDirectory(directory);
            PrivateFiles.Replace(_path, JsonSerializer.SerializeToUtf8Bytes(devices));
            return devices;
        }
        finally
        {
            _gate.Release();
        }
    }
}

internal static class PrivateFiles
{
    public static void CreateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Writes a sibling file and renames it, so a crash never leaves a truncated file.</summary>
    public static void Replace(string path, byte[] content)
    {
        var temporary = path + ".new";
        File.Delete(temporary);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var file = new FileStream(temporary, options))
        {
            file.Write(content);
            file.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
