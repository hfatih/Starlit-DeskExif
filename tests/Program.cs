using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Starlit.DeskExif;

internal static class Program
{
    private const string Secret = "DeskExifFixture_96514";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--snapshot")
        {
            var window = new MainWindow();
            var body = (FrameworkElement)window.Content;
            body.Measure(new Size(1050, 690));
            body.Arrange(new Rect(0, 0, 1050, 690));
            body.UpdateLayout();
            var image = new RenderTargetBitmap(1050, 690, 96, 96, PixelFormats.Pbgra32);
            image.Render(body);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(args[1]);
            encoder.Save(file);
            return 0;
        }

        var root = Directory.CreateTempSubdirectory("deskexif-tests-");
        try
        {
            RunTests(new Cleaner(args.Single()), root);
            return 0;
        }
        finally { root.Delete(true); }
    }

    private static void RunTests(Cleaner tools, DirectoryInfo root)
    {
        var output = root.CreateSubdirectory("çıktı").FullName;
        var jpeg = Path.Combine(root.FullName, "ışık-" + new string('a', 235) + ".jpg");
        MakeImage(jpeg);
        var original = File.ReadAllBytes(jpeg);
        Check(Contains(jpeg, Secret), "JPEG fixture has camera metadata");
        var first = Clean(tools, jpeg, output);
        Check(!Contains(first.Path, Secret), "JPEG camera and GPS removed");
        Check(first.Removed.Any(name => name.Contains("GPSLatitude", StringComparison.Ordinal)), "GPS reported removed");
        Check(first.Kept.Contains("IFD0:Orientation"), "EXIF rotation preserved");
        Check(new JpegBitmapDecoder(new Uri(first.Path), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0].PixelWidth == 12, "JPEG decodes");
        Check(original.SequenceEqual(File.ReadAllBytes(jpeg)), "source bytes untouched");
        var second = Clean(tools, jpeg, output);
        Check(first.Path != second.Path && File.Exists(first.Path), "same name preserves existing output");
        var noOrientation = tools.CleanAsync(jpeg, output, new(false, false), CancellationToken.None).GetAwaiter().GetResult();
        Check(!noOrientation.Kept.Contains("IFD0:Orientation"), "orientation removal option");

        var png = Path.Combine(root.FullName, "hdr.png");
        MakeImage(png);
        var hdr = Clean(tools, png, output);
        Check(Contains(hdr.Path, "cICP") && !Contains(hdr.Path, Secret), "PNG cICP retained, comment removed");
        Check(Contains(hdr.Path, "IDAT"), "PNG image payload remains");

        // Two frames with a GIF comment and WebP XMP respectively.
        const string gifFixture = "R0lGODlhDAAIAIEAAOaApgAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwEAAAAh/hVEZXNrRXhpZkZpeHR1cmVfOTY1MTQAIfkEAAoAAAAsAAAAAAwACAAACBIAAQgcSLCgwYMIEypcyLBhwYAAIfkEAQoAAQAsAAAAAAwACACBOSJEAAAAAAAAAAAACBIAAQgcSLCgwYMIEypcyLBhwYAAOw==";
        const string webpFixture = "UklGRpIBAABXRUJQVlA4WAoAAAAGAAAACwAABwAAQU5JTQYAAAAAAAAAAABBTk1GPgAAAAAAAAAAAAsAAAcAAGQAAAJWUDggJgAAADABAJ0BKgwACAABQCYloAADcAD+7r2RLP//89M/9gf/JHwsAAAAQU5NRjwAAAAAAAAAAAALAAAHAABkAAAAVlA4ICQAAAA0AQCdASoMAAgAAAAmJQAAjDAA/vm+F/61ytWlW/gy22CAAABYTVAg3AAAADx4OnhtcG1ldGEgeG1sbnM6eD0nYWRvYmU6bnM6bWV0YS8nPjxyZGY6UkRGIHhtbG5zOnJkZj0naHR0cDovL3d3dy53My5vcmcvMTk5OS8wMi8yMi1yZGYtc3ludGF4LW5zIyc+PHJkZjpEZXNjcmlwdGlvbiB4bWxuczpkYz0naHR0cDovL3B1cmwub3JnL2RjL2VsZW1lbnRzLzEuMS8nIGRjOmNyZWF0b3I9J0Rlc2tFeGlmRml4dHVyZV85NjUxNCcvPjwvcmRmOlJERj48L3g6eG1wbWV0YT4=";
        var gif = Path.Combine(root.FullName, "animation.gif");
        File.WriteAllBytes(gif, Convert.FromBase64String(gifFixture));
        var cleanedGif = Clean(tools, gif, output);
        var animation = new GifBitmapDecoder(new Uri(cleanedGif.Path), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        Check(!Contains(cleanedGif.Path, Secret) && animation.Frames.Count == 2 && Contains(cleanedGif.Path, "NETSCAPE2.0"), "GIF comment removed, animation preserved");
        var webp = Path.Combine(root.FullName, "animation.webp");
        File.WriteAllBytes(webp, Convert.FromBase64String(webpFixture));
        var cleanedWebp = Clean(tools, webp, output);
        Check(!Contains(cleanedWebp.Path, Secret) && Encoding.Latin1.GetString(File.ReadAllBytes(cleanedWebp.Path)).Split("ANMF").Length == 3,
            "WebP XMP removed, two animation frames preserved");

        var pdf = Path.Combine(root.FullName, "metadata.pdf");
        MakePdf(pdf);
        var rewritten = Clean(tools, pdf, output);
        Check(!Contains(rewritten.Path, Secret) && Contains(rewritten.Path, "/Type /Page"), "PDF metadata purged, pages remain");
        Check(Encoding.Latin1.GetString(File.ReadAllBytes(rewritten.Path)).Split("startxref").Length == 2, "PDF has one revision");
        Check(!Contains(rewritten.Path, "/ModDate"), "PDF modification date removed");

        var fake = Path.Combine(root.FullName, "wrong.jpg");
        File.Copy(png, fake);
        MustFail(() => Clean(tools, fake, output), "renamed file refused");
        var corrupt = Path.Combine(root.FullName, "broken.png");
        File.WriteAllText(corrupt, "not a PNG");
        MustFail(() => Clean(tools, corrupt, output), "corrupt input refused");
        Check(!Directory.EnumerateFiles(output, "wrong*").Any() && !Directory.EnumerateFiles(output, "broken*").Any(), "failed files create no exports");

        var nested = root.CreateSubdirectory("sub");
        var child = Path.Combine(nested.FullName, "nested.png");
        File.Copy(png, child);
        File.WriteAllText(Path.Combine(nested.FullName, "ignore.txt"), "untouched");
        var scan = Cleaner.Scan([nested.FullName, child], CancellationToken.None);
        Check(scan.Files.Count == 1 && scan.Skipped == 1, "folder scan deduplicates and counts unsupported items");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try
        {
            tools.CleanAsync(jpeg, output, new(true, false), cancel.Token).GetAwaiter().GetResult();
            throw new Exception("Cancellation ignored");
        }
        catch (OperationCanceledException) { Console.WriteLine("PASS cancelled job exits"); }
    }

    private static CleanResult Clean(Cleaner tools, string source, string output) =>
        tools.CleanAsync(source, output, new(true, true), CancellationToken.None).GetAwaiter().GetResult();

    private static bool Contains(string path, string text) =>
        Encoding.Latin1.GetString(File.ReadAllBytes(path)).Contains(text, StringComparison.Ordinal);

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    }

    private static void MustFail(Action action, string name)
    {
        try { action(); }
        catch (InvalidDataException) { Console.WriteLine("PASS " + name); return; }
        throw new Exception(name);
    }

    private static void MakeImage(string path)
    {
        var png = path.EndsWith(".png", StringComparison.Ordinal);
        var pixels = BitmapSource.Create(12, 8, 96, 96, PixelFormats.Bgr24, null, new byte[12 * 8 * 3], 36);
        BitmapMetadata? metadata = null;
        BitmapEncoder encoder = png ? new PngBitmapEncoder() : new JpegBitmapEncoder();
        if (!png)
        {
            metadata = new BitmapMetadata("jpg");
            metadata.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
            metadata.SetQuery("/app1/ifd/{ushort=271}", Secret);
            metadata.SetQuery("/app1/ifd/gps/{ushort=1}", "N");
            metadata.SetQuery("/app1/ifd/gps/{ushort=2}", new ulong[] { (1ul << 32) | 20, 1ul << 32, 1ul << 32 });
        }
        encoder.Frames.Add(BitmapFrame.Create(pixels, null, metadata, null));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        var bytes = buffer.ToArray();
        using var file = File.Create(path);
        if (!png) { file.Write(bytes); return; }
        file.Write(bytes, 0, 33);
        WriteChunk(file, "cICP", [9, 16, 0, 1]);
        WriteChunk(file, "tEXt", Encoding.ASCII.GetBytes("Comment\0" + Secret));
        file.Write(bytes, 33, bytes.Length - 33);
    }

    private static void WriteChunk(Stream file, string name, byte[] data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        file.Write(word);
        var body = Encoding.ASCII.GetBytes(name).Concat(data).ToArray();
        file.Write(body);
        uint crc = 0xffffffff;
        foreach (var value in body)
        {
            crc ^= value;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320u : 0);
        }
        BinaryPrimitives.WriteUInt32BigEndian(word, ~crc);
        file.Write(word);
    }

    private static void MakePdf(string path)
    {
        using var pdf = new MemoryStream();
        void Write(string value) => pdf.Write(Encoding.ASCII.GetBytes(value));
        Write("%PDF-1.5\n");
        var xml = "<?xpacket begin=''?><x:xmpmeta xmlns:x='adobe:ns:meta/'><rdf:RDF xmlns:rdf='http://www.w3.org/1999/02/22-rdf-syntax-ns#'><rdf:Description xmlns:pdf='http://ns.adobe.com/pdf/1.3/' pdf:Keywords='" + Secret + "'/></rdf:RDF></x:xmpmeta><?xpacket end='w'?>";
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R /Metadata 5 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> /MediaBox [0 0 100 100] /Contents 4 0 R >>",
            "<< /Length 0 >>\nstream\n\nendstream",
            $"<< /Type /Metadata /Subtype /XML /Length {xml.Length} >>\nstream\n{xml}\nendstream",
            $"<< /Author ({Secret}) /ModDate (D:20241228132300Z) >>"
        };
        var offsets = new List<long>();
        for (int i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Position);
            Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) Write($"{offset:0000000000} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R /Info 6 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(path, pdf.ToArray());
    }
}
