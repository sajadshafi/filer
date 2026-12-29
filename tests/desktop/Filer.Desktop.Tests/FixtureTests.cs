using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Filer.Desktop.Protocol;

namespace Filer.Desktop.Tests;

/// <summary>Consumes the same golden files as the Swift suite (NFR-007).</summary>
public class FixtureTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static JsonElement Load(string name) => JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", name + ".json"))).RootElement;

    private static byte[] Hex(JsonElement element, string property) =>
        Convert.FromHexString(element.GetProperty(property).GetString()!);

    private static string Str(JsonElement element, string property) => element.GetProperty(property).GetString()!;

    [Fact]
    public async Task Frames_round_trip_byte_for_byte()
    {
        foreach (var item in Load("frames").GetProperty("frames").EnumerateArray())
        {
            var bytes = Hex(item, "hex");
            using var frame = await FrameCodec.ReadAsync(new DripStream(bytes), default);
            Assert.NotNull(frame);
            Assert.Equal(item.GetProperty("type").GetInt32(), (int)frame.Type);
            Assert.Equal(Hex(item, "payloadHex"), frame.Payload.ToArray());

            var output = new MemoryStream();
            await FrameCodec.WriteAsync(output, frame.Type, frame.Payload, default);
            Assert.Equal(bytes, output.ToArray());
        }
    }

    [Fact]
    public void Frame_headers_are_bounded()
    {
        foreach (var item in Load("frames").GetProperty("headers").EnumerateArray())
        {
            var bytes = Hex(item, "hex");
            if (item.GetProperty("valid").GetBoolean())
                Assert.Equal(item.GetProperty("length").GetInt32(), FrameHeader.Parse(bytes).PayloadLength);
            else
                Assert.Equal(ErrorCodes.ProtocolError,
                    Assert.Throws<FilerException>(() => FrameHeader.Parse(bytes)).Code);
        }
    }

    [Fact]
    public void Data_header_matches()
    {
        var item = Load("frames").GetProperty("dataHeader");
        var payload = Hex(item, "payloadHex");
        var header = DataHeader.Parse(payload);
        Assert.Equal(new DataHeader(item.GetProperty("transferId").GetGuid(), 7, 2, 524288), header);
        var output = new byte[ProtocolLimits.DataHeaderSize];
        header.Write(output);
        Assert.Equal(payload[..ProtocolLimits.DataHeaderSize], output);
    }

    [Fact]
    public void Messages_decode_strictly_and_round_trip()
    {
        foreach (var item in Load("messages").GetProperty("cases").EnumerateArray())
        {
            var name = Str(item, "name");
            var json = Encoding.UTF8.GetBytes(Str(item, "json"));
            var frameType = (FrameType)item.GetProperty("frameType").GetInt32();
            if (!item.GetProperty("valid").GetBoolean())
            {
                var error = Record.Exception(() => MessageCodec.Decode(frameType, json));
                Assert.True(error is FilerException, $"{name}: {error}");
                Assert.Equal((name, Str(item, "error")), (name, ((FilerException)error).Code));
                continue;
            }

            var message = MessageCodec.Decode(frameType, json);
            var encoded = MessageCodec.Encode(message);
            if (!name.Contains("ignored") && !name.Contains("uppercase"))
            {
                Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(json).RootElement,
                    JsonDocument.Parse(encoded).RootElement), $"{name}: {Encoding.UTF8.GetString(encoded)}");
            }
        }
    }

    [Fact]
    public void Paths_follow_the_shared_rules()
    {
        var root = Load("paths");
        foreach (var path in root.GetProperty("valid").EnumerateArray())
            WirePath.Parse(path.GetString()!);
        foreach (var path in root.GetProperty("unsafe").EnumerateArray())
        {
            var error = Record.Exception(() => WirePath.Parse(path.GetString()!));
            Assert.True(error is FilerException { Code: ErrorCodes.UnsafePath }, $"Accepted: {path}");
            foreach (var part in path.GetString()!.Split('/'))
                WirePath.Parse(WirePath.SanitizeComponent(part));
        }
    }

    [Fact]
    public void Manifests_are_validated()
    {
        foreach (var item in Load("manifests").GetProperty("cases").EnumerateArray())
        {
            var manifest = item.GetProperty("manifest").Deserialize<Manifest>(Web)!;
            var expected = item.TryGetProperty("error", out var code) ? code.GetString() : null;
            var actual = (Record.Exception(manifest.Validate) as FilerException)?.Code;
            Assert.Equal((Str(item, "name"), expected), (Str(item, "name"), actual));
        }
    }

    [Fact]
    public void Pairing_crypto_matches()
    {
        var f = Load("pairing");
        var secret = PairingSecret.Parse(Str(f, "secret"));
        foreach (var typed in f.GetProperty("typedSecrets").EnumerateArray())
            Assert.Equal(secret.Canonical, PairingSecret.Parse(typed.GetString()!).Canonical);
        foreach (var bad in f.GetProperty("invalidSecrets").EnumerateArray())
            Assert.Throws<FilerException>(() => PairingSecret.Parse(bad.GetString()!));

        var session = f.GetProperty("sessionId").GetGuid();
        var publicKey = Hex(f, "clientPublicKeyHex");
        var transcript = new HandshakeTranscript(
            Hex(f, "serverFingerprintHex"), Hex(f, "clientNonceHex"), Hex(f, "serverNonceHex"), publicKey);
        Assert.Equal(Hex(f, "clientFingerprintHex"), KeyFingerprint.OfPublicKey(publicKey));
        Assert.Equal(Hex(f, "clientProofHex"), transcript.ClientProof(secret, session));
        Assert.Equal(Hex(f, "serverProofHex"), transcript.ServerProof(secret, session));
        Assert.Equal(Hex(f, "signedBytesHex"), transcript.SignedBytes());
        var signature = Hex(f, "signatureHex");
        Assert.True(transcript.VerifySignature(signature));
        signature[5] ^= 1;
        Assert.False(transcript.VerifySignature(signature));
        Assert.False((transcript with { ClientPublicKey = [4, .. new byte[64]] }).VerifySignature(signature));

        var uri = f.GetProperty("uri");
        var payload = PairingPayload.Parse(Str(uri, "text"));
        Assert.Equal(Str(uri, "text"), payload.ToUri());
        Assert.Equal(49320, payload.Port);
        Assert.Equal(["192.168.1.20", "10.0.0.5"], payload.Hosts);
        foreach (var bad in f.GetProperty("invalidUris").EnumerateArray())
            Assert.Throws<FilerException>(() => PairingPayload.Parse(bad.GetString()!));
        Assert.DoesNotContain(secret.Canonical, $"{payload} {secret}");
    }

    [Fact]
    public async Task Random_and_mutated_input_only_fails_safely()
    {
        var random = new Random(20261228);
        var seeds = Load("messages").GetProperty("cases").EnumerateArray()
            .Select(c => Encoding.UTF8.GetBytes(Str(c, "json"))).ToList();
        for (var i = 0; i < 50_000; i++)
        {
            byte[] input;
            if (i % 5 == 0)
            {
                input = new byte[random.Next(0, 200)];
                random.NextBytes(input);
            }
            else
            {
                input = (byte[])seeds[random.Next(seeds.Count)].Clone();
                for (var m = random.Next(1, 6); m > 0 && input.Length > 0; m--)
                    input[random.Next(input.Length)] = (byte)random.Next(256);
            }

            AssertSafe(() => MessageCodec.Decode(FrameType.Control, input));
            AssertSafe(() => MessageCodec.Decode(FrameType.Error, input));
            AssertSafe(() => WirePath.Parse(Encoding.Unicode.GetString(input)));
            AssertSafe(() => PairingPayload.Parse("filer://pair?" + Encoding.Latin1.GetString(input)));
            try
            {
                (await FrameCodec.ReadAsync(new MemoryStream([.. "FWP1"u8, .. input]), default))?.Dispose();
            }
            catch (FilerException)
            {
            }
        }
    }

    private static void AssertSafe(Action action)
    {
        var error = Record.Exception(action);
        Assert.True(error is null or FilerException, error?.ToString());
    }

    /// <summary>Returns one byte per read, the worst legal TCP fragmentation.</summary>
    private sealed class DripStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }
}
