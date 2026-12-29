using System.Security.Cryptography;
using Filer.Desktop.Protocol;

namespace Filer.Desktop.Core;

public sealed record PairingOffer(Guid SessionId, PairingSecret Secret, DateTimeOffset ExpiresAt);

/// <summary>
/// Holds at most one open pairing offer. An offer expires, works once, and dies after a few wrong guesses.
/// </summary>
public sealed class PairingManager(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    public const int MaxFailures = 5;

    private readonly Lock _lock = new();
    private PairingOffer? _offer;
    private int _failures;

    public PairingOffer Open()
    {
        lock (_lock)
        {
            _failures = 0;
            return _offer = new PairingOffer(Guid.NewGuid(), PairingSecret.Create(), time.GetUtcNow() + Lifetime);
        }
    }

    public void Close()
    {
        lock (_lock)
            _offer = null;
    }

    public Guid? CurrentSessionId
    {
        get
        {
            lock (_lock)
                return IsLive(_offer) ? _offer!.SessionId : null;
        }
    }

    /// <summary>Verifies the client's proof and uses up the offer. Returns the desktop's own proof.</summary>
    public byte[] Consume(Guid sessionId, byte[] clientProof, HandshakeTranscript transcript)
    {
        lock (_lock)
        {
            if (!IsLive(_offer) || _offer!.SessionId != sessionId)
                throw new FilerException(ErrorCodes.PairingExpired, "The pairing code is no longer valid.");
            var offer = _offer;
            if (!CryptographicOperations.FixedTimeEquals(transcript.ClientProof(offer.Secret, sessionId), clientProof))
            {
                if (++_failures >= MaxFailures)
                    _offer = null;
                throw new FilerException(ErrorCodes.AuthenticationFailed, "Pairing failed.");
            }

            _offer = null;
            return transcript.ServerProof(offer.Secret, sessionId);
        }
    }

    private bool IsLive(PairingOffer? offer) => offer is not null && time.GetUtcNow() < offer.ExpiresAt;
}

/// <summary>An authenticated peer and the limits agreed with it.</summary>
public sealed record AuthenticatedPeer(PeerDevice Device, int MaxChunkSize);

/// <summary>Desktop side of hello and pairing. Nothing else is accepted before it succeeds.</summary>
public sealed class ServerHandshake(
    PairingManager pairing, ITrustedDeviceStore devices, IPairingApprover approver, string deviceName)
{
    private static readonly TimeSpan MessageTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ApprovalTimeout = TimeSpan.FromMinutes(1);

    public async Task<AuthenticatedPeer> RunAsync(ITransferConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            return await AuthenticateAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (FilerException ex) when (ex.Code != ErrorCodes.PeerDisconnected)
        {
            await connection.TrySendErrorAsync(ex.Code).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<AuthenticatedPeer> AuthenticateAsync(ITransferConnection connection, CancellationToken cancellationToken)
    {
        var hello = await connection.ReceiveAsync<Hello>(MessageTimeout, cancellationToken).ConfigureAwait(false);
        if (!hello.Versions.Contains(ProtocolLimits.Version))
            throw new FilerException(ErrorCodes.UnsupportedVersion, "No common protocol version.");

        var nonce = RandomNumberGenerator.GetBytes(ProtocolLimits.NonceSize);
        await connection.SendAsync(new HelloAck
        {
            Version = ProtocolLimits.Version,
            DeviceName = deviceName,
            Nonce = nonce,
            MaxChunkSize = ProtocolLimits.MaxChunkSize,
            PairingSessionId = pairing.CurrentSessionId,
        }, cancellationToken).ConfigureAwait(false);

        // The user may still be typing the code by hand, so this wait lasts as long as the code does.
        var request = await connection.ReceiveAsync<PairRequest>(PairingManager.Lifetime, cancellationToken)
            .ConfigureAwait(false);
        var transcript = new HandshakeTranscript(connection.ServerFingerprint, hello.Nonce, nonce, request.PublicKey);
        if (!transcript.VerifySignature(request.Signature))
            throw new FilerException(ErrorCodes.AuthenticationFailed, "Pairing failed.");

        var device = new PeerDevice(hello.DeviceName, KeyFingerprint.OfPublicKey(request.PublicKey));
        byte[]? proof = null;
        var remembered = true;
        if (request.Mode == PairRequest.TokenMode)
        {
            proof = pairing.Consume(request.SessionId!.Value, request.Proof!, transcript);
            var approval = await ApproveAsync(device, cancellationToken).ConfigureAwait(false);
            if (approval == PairingApproval.Deny)
                throw new FilerException(ErrorCodes.ConsentDenied, "The computer declined the connection.");
            remembered = approval == PairingApproval.AllowAndRemember;
            if (remembered)
                await devices.AddAsync(device, cancellationToken).ConfigureAwait(false);
        }
        else if (!await devices.IsTrustedAsync(device.Fingerprint, cancellationToken).ConfigureAwait(false))
        {
            throw new FilerException(ErrorCodes.AuthenticationFailed, "Pairing failed.");
        }

        await connection.SendAsync(new PairAccepted { Remembered = remembered, Proof = proof }, cancellationToken)
            .ConfigureAwait(false);
        return new AuthenticatedPeer(device, Math.Min(hello.MaxChunkSize, ProtocolLimits.MaxChunkSize));
    }

    private async Task<PairingApproval> ApproveAsync(PeerDevice device, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ApprovalTimeout);
        try
        {
            return await approver.ApproveAsync(device, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new FilerException(ErrorCodes.Timeout, "Nobody approved the connection in time.");
        }
    }
}

public static class ConnectionExtensions
{
    public static ValueTask SendAsync(
        this ITransferConnection connection, ControlMessage message, CancellationToken cancellationToken) =>
        connection.WriteAsync(MessageCodec.FrameTypeOf(message), MessageCodec.Encode(message), cancellationToken);

    /// <summary>Reads exactly the expected message during the handshake; anything else ends it.</summary>
    public static async Task<T> ReceiveAsync<T>(
        this ITransferConnection connection, TimeSpan limit, CancellationToken cancellationToken)
        where T : ControlMessage
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            using var frame = await connection.ReadAsync(timeout.Token).ConfigureAwait(false)
                ?? throw new FilerException(ErrorCodes.PeerDisconnected, "The peer closed the connection.");
            if (frame.Type is not (FrameType.Control or FrameType.Error))
                throw new FilerException(ErrorCodes.ProtocolError, "Unexpected frame during the handshake.");
            return MessageCodec.Decode(frame.Type, frame.Payload.Span) switch
            {
                T expected => expected,
                ErrorMessage error => throw new FilerException(error.Code, "The peer refused the connection."),
                _ => throw new FilerException(ErrorCodes.ProtocolError, "Unexpected message during the handshake."),
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new FilerException(ErrorCodes.Timeout, "The peer did not answer in time.");
        }
    }

    /// <summary>Best effort: tells the peer why the connection is about to close.</summary>
    public static async Task TrySendErrorAsync(this ITransferConnection connection, string code)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await connection.SendAsync(new ErrorMessage { Code = code }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or FilerException or OperationCanceledException or ObjectDisposedException)
        {
            // The connection is already gone, which is what this was about to announce.
        }
    }
}
