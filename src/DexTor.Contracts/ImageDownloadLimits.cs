namespace DexTor.Contracts;

/// <summary>How much the launcher accepts from the server for each thing it fetches, and how long it waits.</summary>
/// <remarks>
/// Every answer is read into memory or onto the person's disk before it has been verified, so
/// each has a ceiling well above what the real file needs and far below what would hurt: a
/// server that answers with gigabytes where 100 bytes are expected is cut off.
/// </remarks>
public static class ImageDownloadLimits
{
    /// <summary>lastversion.link: one address on one line.</summary>
    public const int MaxIndexBytes = 4 * 1024;

    /// <summary>
    /// The release statement, <c>.statement.json</c>: about 330 bytes of canonical JSON. The same
    /// ceiling as DexTor.Release's ImageStatement.MaxBytes, which this project cannot name.
    /// </summary>
    public const int MaxStatementBytes = 1024;

    /// <summary>
    /// The statement's signature, <c>.statement.json.dxsig</c>: base64 of the 3373 DXSIG1 bytes
    /// and one line feed, never more nor less. The same as DexTor.Release's
    /// ImageSigningKey.SignatureFileBytes.
    /// </summary>
    public const int SignatureFileBytes = 4501;

    /// <summary>The image. Releases are about 2 GB; nothing near this size is one.</summary>
    public const long MaxImageBytes = 8L * 1024 * 1024 * 1024;

    /// <summary>How long connecting to the server may take.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    /// <summary>How long one small answer (index, statement, signature) may take from request to last byte.</summary>
    public static readonly TimeSpan SmallResponseTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long the image download may deliver nothing before it counts as broken off.</summary>
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);
}
