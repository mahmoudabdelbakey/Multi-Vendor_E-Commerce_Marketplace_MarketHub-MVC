using System.Buffers.Binary;
using MarketHub.BLL.Interfaces;

namespace MarketHub.BLL.Services;

/// <summary>
/// Settings of <see cref="LocalFileStorage"/>. The MVC project fills <see cref="WebRootPath"/> from IWebHostEnvironment,
/// so the BLL does not need any ASP.NET reference.
/// </summary>
public class FileStorageOptions
{
    /// <summary>Absolute path of the wwwroot folder.</summary>
    public string WebRootPath { get; set; } = string.Empty;

    /// <summary>Folder inside wwwroot where files are written. Relative, forward slashes.</summary>
    public string SubFolder { get; set; } = "uploads/products";

    /// <summary>Largest accepted file. Enforced while copying, because a declared length can not be trusted.</summary>
    public long MaxFileBytes { get; set; } = 2 * 1024 * 1024; // 2 MB

    /// <summary>The only extensions that can be written. Keep in sync with ProductService.</summary>
    public static readonly string[] AllowedExtensions = { ".jpg", ".jpeg", ".png", ".webp" };
}

/// <summary>
/// TASK-18 - local disk implementation of <see cref="IFileStorage"/> (contract frozen in TASK-03).
///
/// Contract:
///  - SaveAsync returns the path RELATIVE to wwwroot with forward slashes and no leading slash,
///    e.g. "uploads/products/3f2a...c1.jpg". A view builds the URL with "/" + path (or Url.Content("~/" + path)).
///  - Expected user errors (wrong type, too big, empty) are thrown as <see cref="InvalidOperationException"/>;
///    ProductService catches exactly that type and turns it into Result.Fail(message).
///  - The user's original file name is never used, so nobody can choose the path or the extension that is written.
///
/// TASK-58 (upload hardening): the real content is checked, not only the name the browser sent.
///  - The first bytes of the file (magic bytes) must be a JPEG, a PNG or a WEBP, and must match the declared extension.
///    A "virus.exe" or "page.html" renamed to "photo.jpg" is refused.
///  - The extension that is written comes from the DETECTED type (.jpg / .png / .webp), never from the user's file name.
///  - The size limit is enforced while copying; the file name is a random GUID; files go to wwwroot/uploads/products,
///    a folder that only holds images (ASP.NET Core serves it as static files and never runs anything from it).
///
/// TASK-59 (corrupt image): a file with a good header but a missing end (cut upload, damaged copy) is refused too.
///  - JPEG must contain the end marker FF D9, PNG must end with its IEND chunk, WEBP must have the length it announces.
/// </summary>
public class LocalFileStorage : IFileStorage
{
    private readonly FileStorageOptions _options;
    private readonly string _webRoot;
    private readonly string _folder;

    public LocalFileStorage(FileStorageOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.WebRootPath))
        {
            throw new ArgumentException("FileStorageOptions.WebRootPath must be set.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.SubFolder) || Path.IsPathRooted(options.SubFolder))
        {
            throw new ArgumentException("FileStorageOptions.SubFolder must be a relative path.", nameof(options));
        }

        if (options.MaxFileBytes <= 0)
        {
            throw new ArgumentException("FileStorageOptions.MaxFileBytes must be greater than 0.", nameof(options));
        }

        _options = options;
        _webRoot = EnsureTrailingSeparator(Path.GetFullPath(options.WebRootPath));
        _folder = EnsureTrailingSeparator(Path.GetFullPath(Path.Combine(options.WebRootPath, options.SubFolder)));

        // The target folder must stay inside wwwroot (blocks a SubFolder such as "..\..\x").
        if (!_folder.StartsWith(_webRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("FileStorageOptions.SubFolder must be inside wwwroot.", nameof(options));
        }
    }

    public async Task<string> SaveAsync(Stream content, string extension, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);

        extension = NormalizeExtension(extension);
        if (!FileStorageOptions.AllowedExtensions.Contains(extension))
        {
            throw new InvalidOperationException(NotAnImage);
        }

        // TASK-58: look at the real content BEFORE anything is written to the disk.
        var header = new byte[HeaderLength];
        var headerLength = await ReadHeaderAsync(content, header, ct);
        if (headerLength == 0)
        {
            throw new InvalidOperationException("The image file is empty.");
        }

        var kind = DetectKind(header.AsSpan(0, headerLength));
        if (kind == ImageKind.Unknown || !ExtensionMatches(kind, extension))
        {
            throw new InvalidOperationException(NotAnImage);
        }

        Directory.CreateDirectory(_folder);

        // TASK-59: the last bytes of the file are remembered while copying, to see that the file is complete.
        var tail = new byte[TailLength];
        var tailCount = 0;
        UpdateTail(tail, ref tailCount, header, headerLength);

        // The extension comes from what the file REALLY is, not from what the user called it.
        var fileName = Guid.NewGuid().ToString("N") + CanonicalExtension(kind);
        var fullPath = Path.Combine(_folder, fileName);

        try
        {
            await using (var target = new FileStream(
                fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 81920, useAsync: true))
            {
                await target.WriteAsync(header.AsMemory(0, headerLength), ct);
                long total = headerLength;

                var buffer = new byte[81920];
                int read;

                while ((read = await content.ReadAsync(buffer.AsMemory(), ct)) > 0)
                {
                    total += read;
                    if (total > _options.MaxFileBytes)
                    {
                        throw new InvalidOperationException(
                            $"The image is too large. The maximum size is {FormatSize(_options.MaxFileBytes)}.");
                    }

                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    UpdateTail(tail, ref tailCount, buffer, read);
                }

                if (!LooksComplete(kind, header, tail.AsSpan(0, tailCount), total))
                {
                    throw new InvalidOperationException(DamagedImage);
                }
            }
        }
        catch
        {
            // The FileStream is already closed here, so the half written file can be removed.
            TryDelete(fullPath);
            throw;
        }

        return _options.SubFolder.Replace('\\', '/').Trim('/') + "/" + fileName;
    }

    public void Delete(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(Path.Combine(_webRoot, relativePath.TrimStart('/', '\\')));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return; // invalid characters or an impossible path: nothing we could have written
        }

        // Only files that this class could have written: inside the upload folder AND with an allowed extension.
        // A bad or malicious path in the database can never delete anything else on the server.
        if (!fullPath.StartsWith(_folder, StringComparison.OrdinalIgnoreCase) ||
            !FileStorageOptions.AllowedExtensions.Contains(Path.GetExtension(fullPath).ToLowerInvariant()))
        {
            return;
        }

        TryDelete(fullPath);
    }

    // ------------------------------------------------------------------ real file type (TASK-58)

    private const string NotAnImage = "The file is not a valid JPG, PNG or WEBP image.";

    /// <summary>12 bytes are enough for every signature below (WEBP needs 12).</summary>
    private const int HeaderLength = 12;

    private enum ImageKind { Unknown, Jpeg, Png, Webp }

    private static async Task<int> ReadHeaderAsync(Stream content, byte[] header, CancellationToken ct)
    {
        var filled = 0;
        while (filled < header.Length)
        {
            var read = await content.ReadAsync(header.AsMemory(filled), ct);
            if (read == 0)
            {
                break; // the file is shorter than the header buffer
            }

            filled += read;
        }

        return filled;
    }

    /// <summary>
    /// JPEG: FF D8 FF. PNG: 89 50 4E 47 0D 0A 1A 0A. WEBP: "RIFF", 4 size bytes, "WEBP".
    /// </summary>
    private static ImageKind DetectKind(ReadOnlySpan<byte> h)
    {
        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF)
        {
            return ImageKind.Jpeg;
        }

        if (h.Length >= 8 && h[0] == 0x89 && h[1] == 0x50 && h[2] == 0x4E && h[3] == 0x47 &&
            h[4] == 0x0D && h[5] == 0x0A && h[6] == 0x1A && h[7] == 0x0A)
        {
            return ImageKind.Png;
        }

        if (h.Length >= 12 &&
            h[0] == (byte)'R' && h[1] == (byte)'I' && h[2] == (byte)'F' && h[3] == (byte)'F' &&
            h[8] == (byte)'W' && h[9] == (byte)'E' && h[10] == (byte)'B' && h[11] == (byte)'P')
        {
            return ImageKind.Webp;
        }

        return ImageKind.Unknown;
    }

    /// <summary>"photo.png" that really is a JPEG is refused: the name and the content must agree.</summary>
    private static bool ExtensionMatches(ImageKind kind, string extension) => kind switch
    {
        ImageKind.Jpeg => extension is ".jpg" or ".jpeg",
        ImageKind.Png => extension == ".png",
        ImageKind.Webp => extension == ".webp",
        _ => false
    };

    private static string CanonicalExtension(ImageKind kind) => kind switch
    {
        ImageKind.Jpeg => ".jpg",
        ImageKind.Png => ".png",
        ImageKind.Webp => ".webp",
        _ => throw new InvalidOperationException(NotAnImage)
    };

    // ------------------------------------------------------------------ damaged files (TASK-59)

    private const string DamagedImage = "The image file looks damaged or incomplete. Please choose another file.";

    /// <summary>How many of the last bytes are kept to look for the end of the file.</summary>
    private const int TailLength = 1024;

    private static readonly byte[] PngEnd = { 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82 }; // "IEND" + its CRC

    /// <summary>Keeps the last <see cref="TailLength"/> bytes seen so far in <paramref name="tail"/>.</summary>
    private static void UpdateTail(byte[] tail, ref int tailCount, byte[] data, int count)
    {
        if (count >= tail.Length)
        {
            Buffer.BlockCopy(data, count - tail.Length, tail, 0, tail.Length);
            tailCount = tail.Length;
            return;
        }

        var keep = Math.Min(tailCount, tail.Length - count);
        Buffer.BlockCopy(tail, tailCount - keep, tail, 0, keep); // move the old end to the front (overlap is handled)
        Buffer.BlockCopy(data, 0, tail, keep, count);
        tailCount = keep + count;
    }

    /// <summary>
    /// Cheap completeness check, no image library needed.
    /// JPEG: the end marker FF D9 can only appear at the real end of the picture data (inside it FF is always followed by 00).
    /// PNG: the last chunk is always IEND. WEBP: the RIFF header announces the size of the rest of the file.
    /// </summary>
    private static bool LooksComplete(ImageKind kind, ReadOnlySpan<byte> header, ReadOnlySpan<byte> tail, long total)
    {
        switch (kind)
        {
            case ImageKind.Jpeg:
                for (var i = 0; i + 1 < tail.Length; i++)
                {
                    if (tail[i] == 0xFF && tail[i + 1] == 0xD9)
                    {
                        return true;
                    }
                }

                return false;

            case ImageKind.Png:
                for (var i = 0; i + PngEnd.Length <= tail.Length; i++)
                {
                    if (tail.Slice(i, PngEnd.Length).SequenceEqual(PngEnd))
                    {
                        return true;
                    }
                }

                return false;

            case ImageKind.Webp:
                // Bytes 4-7 = size of everything after them. A cut file is shorter than that.
                var announced = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
                return announced >= 4 && total >= announced + 8L;

            default:
                return false;
        }
    }

    // ------------------------------------------------------------------ helpers

    private static string NormalizeExtension(string? extension)
    {
        extension = (extension ?? string.Empty).Trim().ToLowerInvariant();
        return extension.StartsWith('.') ? extension : "." + extension;
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / (1024 * 1024)} MB" : $"{bytes / 1024} KB";

    /// <summary>Deleting a file must never break the business operation: an orphan file is the worst case.</summary>
    private static void TryDelete(string fullPath)
    {
        try
        {
            if (File.Exists(fullPath))
            {
                File.Delete(fullPath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
