using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Starlit.DeskExif;

public sealed record CleanOptions(bool KeepOrientation, bool KeepColorProfile);
public sealed record CleanResult(string Path, string[] Removed, string[] Kept);
public sealed record ScanResult(IReadOnlyList<string> Files, int Skipped);

public sealed class Cleaner(string toolDirectory)
{
    private static readonly Dictionary<string, string> Formats = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "JPEG", [".jpeg"] = "JPEG", [".png"] = "PNG",
        [".webp"] = "WEBP", [".gif"] = "GIF", [".pdf"] = "PDF"
    };

    private static readonly Dictionary<string, HashSet<string>> StructuralTags = new()
    {
        ["File"] = Tags("FileType FileTypeExtension MIMEType ImageWidth ImageHeight EncodingProcess BitsPerSample ColorComponents YCbCrSubSampling"),
        ["PNG"] = Tags("ImageWidth ImageHeight BitDepth ColorType Compression Filter Interlace Palette Transparency Gamma WhitePointX WhitePointY RedX RedY GreenX GreenY BlueX BlueY SRGBRendering PixelsPerUnitX PixelsPerUnitY PixelUnits BackgroundColor SignificantBits ColorPrimaries TransferCharacteristics MatrixCoefficients VideoFullRangeFlag FullRangeFlag CICP MasteringDisplayColorVolume ContentLightLevel MaxContentLightLevel MaxFrameAverageLightLevel AnimationFrames AnimationPlays FrameCount PlayCount FrameRate Duration"),
        ["PNG-cICP"] = Tags("ColorPrimaries TransferCharacteristics MatrixCoefficients VideoFullRangeFlag"),
        ["GIF"] = Tags("GIFVersion ImageWidth ImageHeight HasColorMap ColorResolution ColorResolutionDepth BitsPerPixel BackgroundColor TransparentColor AnimationIterations Duration FrameCount"),
        ["RIFF"] = Tags("WebP_Flags ImageWidth ImageHeight VP8Version HorizontalScale VerticalScale AnimationBackgroundColor AnimationLoopCount BackgroundColor LoopCount WidthHeight Duration FrameCount"),
        ["PDF"] = Tags("PDFVersion Linearized PageCount TaggedPDF PageLayout"),
        ["IFD0"] = Tags("Orientation XResolution YResolution ResolutionUnit YCbCrPositioning")
    };

    private static HashSet<string> Tags(string value) => new(value.Split(' '), StringComparer.Ordinal);

    public static ScanResult Scan(IEnumerable<string> paths, CancellationToken token)
    {
        var files = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>(paths.Reverse());
        var skipped = 0;
        while (pending.TryPop(out var entry))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var path = Path.GetFullPath(entry);
                if (!visited.Add(path)) continue;
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReparsePoint)) { skipped++; continue; }
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    foreach (var child in Directory.GetFileSystemEntries(path).OrderDescending(StringComparer.OrdinalIgnoreCase))
                        pending.Push(child);
                }
                else if (Formats.ContainsKey(Path.GetExtension(path))) files.Add(path);
                else skipped++;
            }
            catch (IOException) { skipped++; }
            catch (UnauthorizedAccessException) { skipped++; }
            catch (ArgumentException) { skipped++; }
        }
        return new ScanResult(files, skipped);
    }

    public async Task<CleanResult> CleanAsync(string source, string destination, CleanOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (!Formats.TryGetValue(extension, out var expected))
            throw new InvalidDataException("Bu dosya biçimi desteklenmiyor.");
        if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Sembolik bağlantılar işlenmiyor.");

        var work = Directory.CreateTempSubdirectory("starlit-deskexif-");
        try
        {
            var input = "source" + extension;
            var result = "result" + extension;
            await CopyAsync(source, Path.Combine(work.FullName, input), token).ConfigureAwait(false);
            var before = await ReadAsync(work.FullName, input, expected, token).ConfigureAwait(false);
            if (expected == "PDF")
                await RewritePdfAsync(work.FullName, input, result, token).ConfigureAwait(false);
            else
                await RewriteImageAsync(work.FullName, input, result, before, options, token).ConfigureAwait(false);
            var after = await ReadAsync(work.FullName, result, expected, token).ConfigureAwait(false);

            var residual = after.Keys.Where(tag => IsPrivate(tag, after, options)).Order().Take(6).ToArray();
            if (residual.Length > 0)
                throw new InvalidDataException("Çıktıda doğrulanamayan etiketler: " + string.Join(", ", residual));

            foreach (var (tag, prior) in before)
            {
                var geometry = tag is "File:ImageWidth" or "File:ImageHeight" or "PNG:ImageWidth" or "PNG:ImageHeight"
                    or "GIF:ImageWidth" or "GIF:ImageHeight" or "RIFF:ImageWidth" or "RIFF:ImageHeight" or "PDF:PageCount";
                var orientation = tag == "IFD0:Orientation" && options.KeepOrientation;
                var color = tag == "ICC-header:ProfileID" && options.KeepColorProfile;
                if ((geometry || orientation || color) &&
                    (!after.TryGetValue(tag, out var value) || !JsonElement.DeepEquals(prior, value)))
                    throw new InvalidDataException("Korunması gereken görüntü veya belge bilgisi değişti.");
            }
            var stripped = new CleanOptions(false, false);
            var removed = before.Keys.Where(tag => IsPrivate(tag, before, stripped) && !after.ContainsKey(tag)).Order().ToArray();
            var kept = after.Keys.Where(tag => IsPrivate(tag, after, stripped)).Order().ToArray();
            var path = await ExportAsync(Path.Combine(work.FullName, result), source, destination, token).ConfigureAwait(false);
            return new CleanResult(path, removed, kept);
        }
        finally
        {
            try { work.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task RewriteImageAsync(string work, string input, string result,
        Dictionary<string, JsonElement> before, CleanOptions options, CancellationToken token)
    {
        var arguments = new List<string> { "-m", "-all=" };
        var keep = new List<string>();
        if (options.KeepOrientation && before.ContainsKey("IFD0:Orientation")) keep.Add("-IFD0:Orientation");
        if (options.KeepColorProfile && before.Keys.Any(IsIcc)) keep.Add("-ICC_Profile");
        if (keep.Count > 0) { arguments.AddRange(["-tagsFromFile", "@"]); arguments.AddRange(keep); }
        arguments.AddRange(["-o", result, input]);
        await RunAsync("exiftool", work, token, arguments.ToArray()).ConfigureAwait(false);
    }

    private async Task RewritePdfAsync(string work, string input, string result, CancellationToken token)
    {
        var document = await PdfObjectsAsync(work, input, token).ConfigureAwait(false);
        if (document["encrypt"]?["encrypted"]?.GetValue<bool>() == true)
            throw new InvalidDataException("Şifreli PDF dosyaları desteklenmiyor.");

        var objects = document["qpdf"]![1]!.AsObject();
        if (document["attachments"]?.AsObject().Count > 0 ||
            Visit(objects, (key, value) => key is "/ByteRange" or "/EmbeddedFiles" ||
                  (key is "/Type" or "/FT") && Name(value) is "/Sig" or "/EmbeddedFile"))
            throw new InvalidDataException("İmzalı veya ek dosya içeren PDF dosyaları desteklenmiyor.");

        var trailer = objects["trailer"]!["value"]!.AsObject();
        trailer.Remove("/Info");
        trailer.Remove("/ID");
        var patchObjects = new JsonObject { ["trailer"] = objects["trailer"]!.DeepClone() };
        foreach (var (key, item) in objects)
            if (key != "trailer" && Visit(item, (name, _) => name == "/Metadata", remove: true))
                patchObjects[key] = item!.DeepClone();
        var patch = new JsonObject { ["qpdf"] = new JsonArray(document["qpdf"]![0]!.DeepClone(), patchObjects) };
        const string patchPath = "update.json";
        await File.WriteAllTextAsync(Path.Combine(work, patchPath), patch.ToJsonString(), token).ConfigureAwait(false);

        await RunAsync("qpdf", work, token, input, "--update-from-json=" + patchPath, result).ConfigureAwait(false);
        await RunAsync("qpdf", work, token, "--check", result).ConfigureAwait(false);
        var clean = (await PdfObjectsAsync(work, result, token).ConfigureAwait(false))["qpdf"]![1]!;
        if (clean["trailer"]!["value"]!.AsObject().ContainsKey("/Info") ||
            Visit(clean, (key, value) => key == "/Metadata" || key == "/Type" && Name(value) == "/Metadata"))
            throw new InvalidDataException("PDF metadata temizliği doğrulanamadı.");
    }

    private async Task<JsonObject> PdfObjectsAsync(string work, string file, CancellationToken token) =>
        JsonNode.Parse(await RunAsync("qpdf", work, token, "--json", "--json-key=qpdf",
            "--json-key=encrypt", "--json-key=attachments", file).ConfigureAwait(false))!.AsObject();

    private static string? Name(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var name) ? name : null;

    private static bool Visit(JsonNode? node, Func<string, JsonNode?, bool> match, bool remove = false)
    {
        var found = false;
        if (node is JsonObject obj)
        {
            foreach (var (key, value) in obj.ToArray())
            {
                if (match(key, value))
                {
                    if (!remove) return true;
                    obj.Remove(key);
                    found = true;
                }
                else found |= Visit(value, match, remove);
            }
        }
        else if (node is JsonArray array)
            foreach (var child in array) found |= Visit(child, match, remove);
        return found;
    }

    private async Task<Dictionary<string, JsonElement>> ReadAsync(string work, string file, string expected, CancellationToken token)
    {
        var output = await RunAsync("exiftool", work, token,
            "-j", "-G1", "-s", "-n", "-validate", "-warning", "-error", "-all", file).ConfigureAwait(false);
        using var document = JsonDocument.Parse(output);
        var tags = document.RootElement[0].EnumerateObject().GroupBy(tag => tag.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Value.Clone(), StringComparer.Ordinal);
        var actual = tags.TryGetValue("File:FileType", out var type) ? type.GetString() : null;
        if (actual == "Extended WEBP") actual = "WEBP";
        if (actual != expected)
            throw new InvalidDataException("Dosyanın içeriği uzantısıyla eşleşmiyor.");
        if (tags.ContainsKey("ExifTool:Error") ||
            tags.TryGetValue("ExifTool:Validate", out var validation) &&
            validation.ToString().Contains("Error", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Dosya yapısında hata bulundu.");
        return tags;
    }

    private static bool IsIcc(string key) => key.StartsWith("ICC", StringComparison.Ordinal);

    private static bool IsPrivate(string key, Dictionary<string, JsonElement> tags, CleanOptions options)
    {
        var parts = key.Split(':', 2);
        if (parts.Length == 1) return false;
        var group = parts[0];
        if (group is "System" or "ExifTool" or "Composite" or "JFIF" or "Adobe") return false;
        var keepOrientation = options.KeepOrientation && tags.ContainsKey("IFD0:Orientation");
        if (key == "File:ExifByteOrder") return !keepOrientation;
        if (group == "IFD0" && !keepOrientation) return true;
        if (StructuralTags.TryGetValue(group, out var safe) && safe.Contains(parts[1])) return false;
        return !(options.KeepColorProfile && IsIcc(key));
    }

    private static async Task CopyAsync(string source, string destination, CancellationToken token)
    {
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        await input.CopyToAsync(output, token).ConfigureAwait(false);
    }

    private static async Task<string> ExportAsync(string local, string source, string destination, CancellationToken token)
    {
        var folder = Path.GetFullPath(destination);
        var temp = Path.Combine(folder, ".deskexif-" + Guid.NewGuid().ToString("N") + ".tmp");
        var extension = Path.GetExtension(source);
        var stem = Path.GetFileNameWithoutExtension(source);
        try
        {
            await CopyAsync(local, temp, token).ConfigureAwait(false);
            for (var index = 1; index <= 10000; index++)
            {
                token.ThrowIfCancellationRequested();
                var suffix = index == 1 ? "-clean" : $"-clean-{index}";
                var length = Math.Min(stem.Length, 240 - extension.Length - suffix.Length);
                if (length < stem.Length && char.IsHighSurrogate(stem[length - 1])) length--;
                var path = Path.Combine(folder, stem[..length].TrimEnd('.', ' ') + suffix + extension);
                try { File.Move(temp, path, overwrite: false); return path; }
                catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { }
            }
            throw new IOException("Benzersiz bir çıktı adı oluşturulamadı.");
        }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private async Task<string> RunAsync(string name, string work, CancellationToken token, params string[] args)
    {
        token.ThrowIfCancellationRequested();
        var executable = Path.Combine(toolDirectory, name, name + ".exe");
        if (!File.Exists(executable))
            throw new IOException($"{name} bulunamadı. ZIP paketinin tamamını çıkarın.");
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (name == "exiftool")
        {
            info.Environment["LC_ALL"] = "C";
            info.ArgumentList.Add("-config");
            info.ArgumentList.Add("");
        }
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException($"{name} başlatılamadı.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var stdout = await output.ConfigureAwait(false);
            var stderr = await error.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var message = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
                throw new InvalidDataException($"{name} dosyayı işleyemedi. {message[..Math.Min(message.Length, 220)]}".Trim());
            }
            return stdout;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new IOException($"{name} işlemi zaman aşımına uğradı.");
        }
    }
}
