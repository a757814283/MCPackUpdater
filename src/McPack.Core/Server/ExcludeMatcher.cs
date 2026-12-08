using System.Text;
using System.Text.RegularExpressions;

namespace McPack.Core.Server;

/// <summary>
/// 对“相对 source_dir 的 posix 路径”应用 fnmatch 风格黑名单。
///
/// 与 Python fnmatch 一致，* 会匹配 /，因此 "*.bak" 也能命中子目录下的备份文件。
/// Windows 目标下大小写不敏感；空行及以 # 开头的行视为注释。
/// </summary>
public sealed class ExcludeMatcher
{
    private readonly Rule[] _rules;

    public ExcludeMatcher(IEnumerable<string>? patterns)
    {
        var rules = new List<Rule>();
        var normalizedPatterns = new List<string>();

        if (patterns is not null)
        {
            foreach (var rawPattern in patterns)
            {
                if (rawPattern is null)
                {
                    continue;
                }

                var pattern = rawPattern.Trim();
                if (pattern.Length == 0 || pattern[0] == '#')
                {
                    continue;
                }

                // 用户从 Windows 路径习惯写反斜杠时也接受；manifest 路径本身始终使用 /。
                pattern = pattern.Replace('\\', '/');

                Regex regex;
                try
                {
                    regex = new Regex(
                        BuildRegex(pattern),
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
                }
                catch (ArgumentException exception)
                {
                    throw new ArgumentException($"无效的排除模式：{pattern}", nameof(patterns), exception);
                }

                normalizedPatterns.Add(pattern);
                rules.Add(new Rule(pattern, regex));
            }
        }

        _rules = rules.ToArray();
        Patterns = normalizedPatterns.AsReadOnly();
    }

    public IReadOnlyList<string> Patterns { get; }

    public bool IsExcluded(string relativePosixPath, out string? matchingPattern)
    {
        var path = relativePosixPath.Replace('\\', '/');
        foreach (var rule in _rules)
        {
            if (rule.Regex.IsMatch(path))
            {
                matchingPattern = rule.Pattern;
                return true;
            }
        }

        matchingPattern = null;
        return false;
    }

    private static string BuildRegex(string glob)
    {
        var builder = new StringBuilder("^");

        for (var index = 0; index < glob.Length; index++)
        {
            var character = glob[index];
            switch (character)
            {
                case '*':
                    builder.Append(".*");
                    break;
                case '?':
                    builder.Append('.');
                    break;
                case '[':
                    index = AppendCharacterClass(glob, index, builder);
                    break;
                default:
                    builder.Append(Regex.Escape(character.ToString()));
                    break;
            }
        }

        builder.Append('$');
        return builder.ToString();
    }

    private static int AppendCharacterClass(string glob, int openIndex, StringBuilder builder)
    {
        var closeIndex = glob.IndexOf(']', openIndex + 1);
        if (closeIndex < 0)
        {
            builder.Append(@"\[");
            return openIndex;
        }

        var content = glob[(openIndex + 1)..closeIndex];
        if (content.Length == 0)
        {
            builder.Append(@"\[\]");
            return closeIndex;
        }

        builder.Append('[');
        var start = 0;
        if (content[0] is '!' or '^')
        {
            builder.Append('^');
            start = 1;
        }

        for (var index = start; index < content.Length; index++)
        {
            var character = content[index];
            if (character is '\\' or ']' or '[')
            {
                builder.Append('\\');
            }

            builder.Append(character);
        }

        builder.Append(']');
        return closeIndex;
    }

    private sealed record Rule(string Pattern, Regex Regex);
}
