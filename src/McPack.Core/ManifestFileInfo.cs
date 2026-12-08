namespace McPack.Core;

/// <summary>
/// manifest 中单个文件的校验信息。
/// </summary>
public sealed record ManifestFileInfo
{
    public ManifestFileInfo(string sha1, long size)
    {
        if (!IsValidSha1(sha1))
        {
            throw new ManifestFormatException("SHA-1 必须是 40 位小写十六进制字符串");
        }

        if (size < 0)
        {
            throw new ManifestFormatException("文件大小不能为负数");
        }

        Sha1 = sha1;
        Size = size;
    }

    public string Sha1 { get; }

    public long Size { get; }

    public static bool IsValidSha1(string? value)
    {
        if (value is not { Length: 40 })
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!((character >= '0' && character <= '9') ||
                  (character >= 'a' && character <= 'f')))
            {
                return false;
            }
        }

        return true;
    }
}
