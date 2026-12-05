using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SoulLink.Plugins.BgiAnomaly;

internal sealed class AnomalyStore(string directory)
{
    private const int MaxTemplateFileSize = 8 * 1024 * 1024;
    private readonly string _configuration = Path.Combine(directory, "rules.json");
    private readonly string _templates = Path.Combine(directory, "templates");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    internal FileStream Acquire()
    {
        Directory.CreateDirectory(directory);
        return new(Path.Combine(directory, "monitor.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal AnomalyConfig Read()
    {
        if (!File.Exists(_configuration)) return new();
        using var input = File.OpenRead(_configuration);
        if (input.Length > 256 * 1024) throw new InvalidDataException("异常识别规则文件过大。");
        return JsonSerializer.Deserialize<AnomalyConfig>(input, JsonOptions)
            ?? throw new InvalidDataException("无法读取异常识别规则。");
    }

    internal void Write(AnomalyConfig config)
    {
        string temporary = _configuration + ".tmp";
        try
        {
            using (var output = File.Create(temporary))
            {
                JsonSerializer.Serialize(output, config, JsonOptions);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, _configuration, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    internal string WriteTemplate(byte[] bytes)
    {
        Directory.CreateDirectory(_templates);
        string name = Guid.NewGuid().ToString("N");
        using var file = File.Open(Path.Combine(_templates, name), FileMode.CreateNew);
        file.Write(bytes);
        return name;
    }

    internal static bool IsTemplateName(string? name) => Guid.TryParseExact(name, "N", out _);

    internal byte[] ReadTemplate(string name)
    {
        if (!IsTemplateName(name)) throw new InvalidDataException("模板文件标识无效。");
        return ReadImageFile(Path.Combine(_templates, name));
    }

    internal void DeleteUnusedTemplates(AnomalyConfig config)
    {
        if (!Directory.Exists(_templates)) return;
        var used = config.Rules.Select(rule => rule.TemplateFile).ToHashSet(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(_templates))
        {
            string name = Path.GetFileName(path);
            if (IsTemplateName(name) && !used.Contains(name)) File.Delete(path);
        }
    }

    internal static byte[] ReadImageFile(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > MaxTemplateFileSize)
            throw new InvalidDataException("请选择不超过 8 MB 的图片。");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    internal static BitmapSource Decode(byte[] bytes)
    {
        using var input = new MemoryStream(bytes, writable: false);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
        var frame = decoder.Frames[0];
        if (!AnomalyImage.IsSupportedSize(frame.PixelWidth, frame.PixelHeight))
            throw new InvalidDataException("图片尺寸超出支持范围。");
        var cached = new CachedBitmap(frame, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        cached.Freeze();
        return cached;
    }

    internal static AnomalyImage Pixels(BitmapSource image)
    {
        var source = image.Format == PixelFormats.Bgra32 ? image : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        int stride = checked(source.PixelWidth * 4);
        var bytes = new byte[checked(source.PixelHeight * stride)];
        source.CopyPixels(bytes, stride, 0);
        return new(source.PixelWidth, source.PixelHeight, bytes);
    }
}
