using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace McPack.Core;

/// <summary>
/// manifest.json 的稳定序列化与严格反序列化。
/// </summary>
public static class ManifestJson
{
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 生成 UTF-8 编码、字段顺序固定、files 按路径排序的 JSON，并以与当前平台一致的换行符结尾。
    /// </summary>
    public static byte[] Serialize(ManifestDocument manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        using var stream = new MemoryStream();

        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteNumber("manifestVersion", manifest.ManifestVersion);
            writer.WriteString("packVersion", manifest.PackVersion);
            writer.WriteString("generatedAt", manifest.GeneratedAt);
            writer.WriteStartObject("files");

            foreach (var path in manifest.Files.Keys.OrderBy(static p => p, StringComparer.Ordinal))
            {
                var file = manifest.Files[path];
                writer.WriteStartObject(path);
                writer.WriteString("sha1", file.Sha1);
                writer.WriteNumber("size", file.Size);
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        stream.Write(Encoding.UTF8.GetBytes(Environment.NewLine));
        return stream.ToArray();
    }

    public static ManifestDocument Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Deserialize(Encoding.UTF8.GetBytes(json));
    }

    /// <summary>
    /// 解析 manifest。JSON 结构错误抛 <see cref="ManifestFormatException"/>；
    /// 路径不合法抛 <see cref="UnsafeManifestPathException"/>（包含全部违规路径）。
    /// 本方法只处理内存中的文本，不会触碰磁盘。
    /// </summary>
    public static ManifestDocument Deserialize(ReadOnlyMemory<byte> utf8Json)
    {
        // 容忍 UTF-8 BOM；自己生成的 manifest 不会带 BOM。
        if (utf8Json.Length >= 3 &&
            utf8Json.Span[0] == 0xEF &&
            utf8Json.Span[1] == 0xBB &&
            utf8Json.Span[2] == 0xBF)
        {
            utf8Json = utf8Json[3..];
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8Json);
        }
        catch (JsonException exception)
        {
            throw new ManifestFormatException(
                $"manifest 不是合法的 JSON：{exception.Message}",
                exception);
        }

        using (document)
        {
            return ParseRoot(document.RootElement);
        }
    }

    private static ManifestDocument ParseRoot(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ManifestFormatException("manifest 顶层必须是 JSON 对象");
        }

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!fields.TryAdd(property.Name, property.Value))
            {
                throw new ManifestFormatException($"manifest 顶层字段重复：{property.Name}");
            }
        }

        var versionElement = GetRequired(fields, "manifestVersion", "manifest ");
        if (versionElement.ValueKind != JsonValueKind.Number ||
            !versionElement.TryGetInt32(out var manifestVersion))
        {
            throw new ManifestFormatException("manifestVersion 必须是整数");
        }

        var packVersionElement = GetRequired(fields, "packVersion", "manifest ");
        if (packVersionElement.ValueKind != JsonValueKind.String)
        {
            throw new ManifestFormatException("packVersion 必须是字符串");
        }

        var packVersion = packVersionElement.GetString();
        if (string.IsNullOrWhiteSpace(packVersion))
        {
            throw new ManifestFormatException("packVersion 不能为空");
        }

        var generatedAtElement = GetRequired(fields, "generatedAt", "manifest ");
        if (generatedAtElement.ValueKind != JsonValueKind.String)
        {
            throw new ManifestFormatException("generatedAt 必须是字符串");
        }

        var generatedAt = generatedAtElement.GetString();
        if (string.IsNullOrWhiteSpace(generatedAt))
        {
            throw new ManifestFormatException("generatedAt 不能为空");
        }

        var filesElement = GetRequired(fields, "files", "manifest ");
        if (filesElement.ValueKind != JsonValueKind.Object)
        {
            throw new ManifestFormatException("files 必须是 JSON 对象");
        }

        var files = new Dictionary<string, ManifestFileInfo>(StringComparer.Ordinal);
        foreach (var fileProperty in filesElement.EnumerateObject())
        {
            if (files.ContainsKey(fileProperty.Name))
            {
                throw new ManifestFormatException($"manifest 中文件路径重复：{fileProperty.Name}");
            }

            files.Add(fileProperty.Name, ParseFileEntry(fileProperty.Value, fileProperty.Name));
        }

        // 路径在所有字段解析完成后由 ManifestDocument 一次性校验，客户端可以报告全部违规项。
        return new ManifestDocument(manifestVersion, packVersion!, generatedAt!, files);
    }

    private static ManifestFileInfo ParseFileEntry(JsonElement entry, string path)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw new ManifestFormatException($"文件 \"{path}\" 的条目必须是 JSON 对象");
        }

        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in entry.EnumerateObject())
        {
            if (!fields.TryAdd(property.Name, property.Value))
            {
                throw new ManifestFormatException($"文件 \"{path}\" 的字段重复：{property.Name}");
            }
        }

        var context = $"文件 \"{path}\" ";

        var sha1Element = GetRequired(fields, "sha1", context);
        if (sha1Element.ValueKind != JsonValueKind.String)
        {
            throw new ManifestFormatException($"{context}的 sha1 必须是字符串");
        }

        var sha1 = sha1Element.GetString();
        if (!ManifestFileInfo.IsValidSha1(sha1))
        {
            throw new ManifestFormatException($"{context}的 sha1 必须是 40 位小写十六进制字符串");
        }

        var sizeElement = GetRequired(fields, "size", context);
        if (sizeElement.ValueKind != JsonValueKind.Number ||
            !sizeElement.TryGetInt64(out var size) ||
            size < 0)
        {
            throw new ManifestFormatException($"{context}的 size 必须是非负整数");
        }

        return new ManifestFileInfo(sha1!, size);
    }

    private static JsonElement GetRequired(
        IReadOnlyDictionary<string, JsonElement> fields,
        string fieldName,
        string context)
    {
        if (!fields.TryGetValue(fieldName, out var value))
        {
            throw new ManifestFormatException($"{context}缺少字段：{fieldName}");
        }

        return value;
    }
}
