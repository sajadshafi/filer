using Filer.Desktop.Protocol;

namespace Filer.Desktop.App;

/// <summary>What the user reads for each error code: what happened, then what to do.</summary>
public static class ErrorText
{
    public static string For(string? code) => code switch
    {
        null => "",
        ErrorCodes.UnsupportedVersion => "The two apps are different versions. Update Filer on both devices.",
        ErrorCodes.AuthenticationFailed => "The device could not be verified. Show a new code and pair again.",
        ErrorCodes.PairingExpired => "The pairing code has expired or was already used. Show a new code.",
        ErrorCodes.ConsentDenied => "The request was declined.",
        ErrorCodes.InvalidManifest => "This selection can't be sent. Try fewer files, up to 5,000 at a time.",
        ErrorCodes.UnsafePath => "A file name or folder isn't safe to use here, so it was refused.",
        ErrorCodes.NameConflict => "A file with that name already exists. Nothing was overwritten.",
        ErrorCodes.InsufficientStorage => "There isn't enough free space. Free some up, then send again.",
        ErrorCodes.IntegrityMismatch => "The file changed or was damaged on the way, so it was discarded. Send it again.",
        ErrorCodes.PeerDisconnected => "The connection was lost. Keep Filer open on the iPhone, reconnect, then send again.",
        ErrorCodes.Cancelled => "Cancelled.",
        ErrorCodes.Timeout => "The other device didn't answer in time. Check that it's awake, then try again.",
        ErrorCodes.TransportUnavailable => "No usable network was found. Join the iPhone's hotspot or plug in the cable.",
        ErrorCodes.PermissionDenied => "A file or folder couldn't be opened. Check that it still exists and isn't in use.",
        _ => "Something went wrong. Try again.",
    };
}
