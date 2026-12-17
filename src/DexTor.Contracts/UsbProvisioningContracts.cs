using System.Text.Json;

namespace DexTor.Contracts;

public sealed record UsbPhysicalIdentity(
    int DiskNumber,
    string UniqueId,
    string SerialNumber,
    long CapacityBytes,
    string BusType,
    string FriendlyName,
    bool IsBoot,
    bool IsSystem,
    bool IsReadOnly);

/// <param name="SystemImageSignature">
/// The release key's DXSIG1 signature of <paramref name="SystemImageStatement"/>, base64 of the
/// published <c>.statement.json.dxsig</c> file. The elevated provisioner verifies it with the
/// release key and requires the statement to state the size, SHA-256 and SHA-512 it computes
/// itself, so nothing in this request - which lives in a folder any program of the user can
/// write to - decides what image may be written: only an image the release key's signed
/// statement describes is.
/// </param>
/// <param name="SystemImageStatement">
/// The image's release statement, base64 of the published <c>.statement.json</c> file's exact
/// bytes; believed only once the signature holds.
/// </param>
/// <param name="DataImageSizeBytes">
/// The size <c>data.img</c> is created with. For a new stick the launcher plans it from the
/// drive and the image; for an update it is the size of the storage that is being kept, so the
/// file that comes back is the file that was there. Either way the provisioner refuses, before
/// it changes the disk, a size that does not fit beside the image.
/// </param>
/// <param name="SystemImageVersion">
/// The DexTor OS version as the image's file name states it ("1.1.49"), recorded in the stick's
/// metadata so a later start can tell whether the server has a newer one. Not authenticated:
/// the release signature covers the image's bytes, not its name.
/// </param>
/// <param name="SystemImageFileName">The image's published file name, recorded with the version.</param>
/// <param name="StorageBackupManifestPath">
/// Set for an update or a recovery: the manifest of a verified copy of Secure Storage in the
/// launcher's backup folder (see <see cref="StorageBackupStore"/>). The provisioner puts the
/// copy back into the new <c>data.img</c> and marks the stick ready only once the file on the
/// stick hashes to the manifest's SHA-256.
/// </param>
/// <param name="StorageBackupManifestSha256">
/// SHA-256 of the manifest file. Required with the path: the request is bound to the elevated
/// start by its own hash, and this binds the manifest - and through it the storage - to the request.
/// </param>
public sealed record UsbProvisioningRequest(
    Guid RequestId,
    UsbPhysicalIdentity Device,
    string SystemImagePath,
    string ExpectedSystemImageSha256,
    long DataImageSizeBytes,
    bool ConfirmErase,
    string? SystemImageSignature = null,
    string? SystemImageVersion = null,
    string? SystemImageFileName = null,
    string? StorageBackupManifestPath = null,
    string? StorageBackupManifestSha256 = null,
    string? SystemImageStatement = null);

public enum UsbProvisioningStatus
{
    Rejected,
    FailedBeforeDiskChange,
    InterruptedAfterDiskChange,
    Complete
}

public enum UsbProvisioningStage
{
    Validating,
    CleaningDisk,
    WritingSystemImage,
    FormattingDataVolume,
    WaitingForDataVolume,
    CopyingWindowsImage,
    CreatingPrivateStorage,
    Verifying,
    Complete,

    /// <summary>
    /// The device dropped off the bus and is being waited for by identity.
    /// </summary>
    /// <remarks>
    /// Reported so the operator sees that DexTor is waiting for their stick rather than
    /// hanging, and so reconnecting it is visibly the thing that resumes the run. Appended
    /// rather than inserted: the stage travels between the two processes as its numeric
    /// value, and renumbering the existing steps would change what a progress file means.
    /// </remarks>
    WaitingForDevice,

    /// <summary>
    /// The kept Secure Storage is being written back into the new <c>data.img</c> and read
    /// back from the stick. Only during an update or a recovery. Appended, not inserted.
    /// </summary>
    RestoringPrivateStorage
}

/// <summary>What the elevated provisioner is doing now, for the wizard to show.</summary>
/// <remarks>
/// <see cref="BytesDone"/> and <see cref="BytesTotal"/> are filled in while a stage moves a
/// known amount of data - writing the image, reading it back, copying and hashing it -
/// so a stage that takes minutes shows movement instead of a bar that stands still.
/// Both are zero for stages without a size, and for progress files written before they
/// existed.
/// </remarks>
public sealed record UsbProvisioningProgress(
    Guid RequestId,
    UsbProvisioningStage Stage,
    DateTimeOffset UpdatedUtc,
    long BytesDone = 0,
    long BytesTotal = 0);

/// <summary>
/// What kind of thing went wrong, where the kind changes what the operator should do.
/// </summary>
/// <remarks>
/// Added so the launcher can stop telling someone to check the USB connection or find
/// another drive when the fault is in the downloaded image. Optional and defaulted, so a
/// result written by an older provisioner still deserializes.
/// </remarks>
public enum UsbProvisioningFailure
{
    /// <summary>Not classified; the message is all there is.</summary>
    Unspecified,

    /// <summary>The Live image's boot assets are missing, unreadable or ambiguous.</summary>
    LiveImageBootAssets,

    /// <summary>The chosen device left the bus and did not come back in time.</summary>
    DeviceDisappeared,

    /// <summary>
    /// A different device now answers on the chosen disk number, so nothing was touched.
    /// </summary>
    DeviceReplaced,

    /// <summary>The device is present but Windows cannot reach its media.</summary>
    DeviceNotReady,

    /// <summary>The device refuses writes.</summary>
    DeviceWriteProtected,

    /// <summary>Something else on this computer is holding the device or its volume.</summary>
    DeviceBusy,

    /// <summary>
    /// The device was there and answered, but refused to store data partway through. A
    /// retry after a fresh start often clears it; a refusal at the same place again
    /// points at a faulty stick or one whose capacity is fake. Appended, not inserted:
    /// the value travels between processes as a number.
    /// </summary>
    DeviceFaulty,

    /// <summary>
    /// The image is not the one the DexTor OS release key signed: its signature is missing
    /// or does not match the bytes on disk. Nothing was written. Appended, not inserted.
    /// </summary>
    ImageNotAuthentic,

    /// <summary>
    /// The copy of Secure Storage on the PC was refused before anything was written: it is not
    /// in the launcher's backup folder, is not a verified one, or no longer rebuilds the image
    /// it was made from. The stick is unchanged. Appended, not inserted.
    /// </summary>
    StorageBackupInvalid,

    /// <summary>
    /// The stick was rewritten but Secure Storage on it does not hash to what was saved, or
    /// could not be written back. The stick is not marked ready and the copy on the PC is kept.
    /// </summary>
    StorageRestoreFailed,

    /// <summary>
    /// The storage that is being kept does not fit on this drive beside the new image. Nothing
    /// was written.
    /// </summary>
    StorageDoesNotFit
}

public sealed record UsbProvisioningResult(
    Guid RequestId,
    UsbProvisioningStatus Status,
    string Message,
    string? DataVolumeRoot = null,
    string? SystemImagePath = null,
    string? DataImagePath = null,
    string? VerifiedSystemImageSha256 = null,
    UsbProvisioningFailure Failure = UsbProvisioningFailure.Unspecified,
    string? Diagnostic = null,
    long? FailureOffsetBytes = null,
    string? RestoredStorageSha256 = null,
    bool DiskUnchanged = false)
{
    // RestoredStorageSha256: the SHA-256 of data.img as read back from the stick after Secure
    // Storage was restored into it, reported only once the stick has also been marked ready
    // (device.json then names the copy) - on success, and on a failure that came after that
    // point. Null when nothing was restored or the stick is not ready. The launcher deletes
    // its copy only when this equals the copy's own SHA-256.
    //
    // DiskUnchanged: true only where the provisioner itself established that it had not yet
    // made its first change to the disk when it stopped. False says nothing either way - a
    // result that could not say (an error while reporting an error, a result from elsewhere)
    // must never be read as "nothing was written".
    public bool Success => Status == UsbProvisioningStatus.Complete;
}

/// <summary>One line of the creation journal, as the elevated provisioner reports it.</summary>
/// <param name="State">
/// Set when the entry is a step the journal's <c>.json</c> keeps as the last state; null for
/// a line that only goes to the <c>.log</c>.
/// </param>
public sealed record UsbProvisioningJournalEntry(
    DateTimeOffset Utc,
    string Text,
    string? State = null,
    string? Detail = null);

/// <summary>
/// One message from the elevated provisioner to the launcher that started it.
/// </summary>
/// <remarks>
/// Exactly one of the three is set. The provisioner sends these over a pipe the launcher
/// created and writes no file of its own outside the USB drive: progress, journal and result
/// used to be files at paths taken from the command line, in a folder that needs no rights to
/// plant a link in - and the process writing them runs as administrator.
/// </remarks>
public sealed record UsbProvisioningEvent(
    Guid RequestId,
    UsbProvisioningProgress? Progress = null,
    UsbProvisioningJournalEntry? Journal = null,
    UsbProvisioningResult? Result = null);

public static class UsbProvisioningSerializer
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    public static string SerializeRequest(UsbProvisioningRequest request) =>
        JsonSerializer.Serialize(request, JsonOptions);

    public static UsbProvisioningRequest? DeserializeRequest(string json) =>
        JsonSerializer.Deserialize<UsbProvisioningRequest>(json, JsonOptions);

    public static string SerializeResult(UsbProvisioningResult result) =>
        JsonSerializer.Serialize(result, JsonOptions);

    public static UsbProvisioningResult? DeserializeResult(string json) =>
        JsonSerializer.Deserialize<UsbProvisioningResult>(json, JsonOptions);

    public static string SerializeProgress(UsbProvisioningProgress progress) =>
        JsonSerializer.Serialize(progress, JsonOptions);

    public static UsbProvisioningProgress? DeserializeProgress(string json) =>
        JsonSerializer.Deserialize<UsbProvisioningProgress>(json, JsonOptions);

    /// <summary>One event as a single line of JSON: the pipe carries one per line.</summary>
    public static string SerializeEvent(UsbProvisioningEvent message) =>
        JsonSerializer.Serialize(message, JsonOptions);

    public static UsbProvisioningEvent? DeserializeEvent(string json) =>
        JsonSerializer.Deserialize<UsbProvisioningEvent>(json, JsonOptions);
}
