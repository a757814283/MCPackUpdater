namespace McPack.Core;

/// <summary>
/// manifest 本身或路径不合法的可读异常基类。
/// </summary>
public class ManifestException : Exception
{
    public ManifestException(string message)
        : base(message)
    {
    }

    public ManifestException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// manifest 的 JSON 结构、字段类型或取值不合法。
/// </summary>
public sealed class ManifestFormatException : ManifestException
{
    public ManifestFormatException(string message)
        : base(message)
    {
    }

    public ManifestFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
