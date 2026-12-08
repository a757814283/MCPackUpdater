using McPack.Core.Server;

namespace McPack.Core.Tests;

public sealed class ExcludeMatcherTests
{
    [Theory]
    [InlineData("mods/example.bak")]
    [InlineData("deep/nested/example.bak")]
    [InlineData(".git/config")]
    [InlineData(".git/objects/ab/cdef")]
    [InlineData("manifest.json")]
    [InlineData("config/foo.LANG.BAK")]
    public void Default_style_patterns_match_expected_paths(string path)
    {
        var matcher = new ExcludeMatcher(new[]
        {
            "*.bak",
            ".git/**",
            "manifest.json",
            "*.lang.bak",
        });

        Assert.True(matcher.IsExcluded(path, out var pattern));
        Assert.False(string.IsNullOrWhiteSpace(pattern));
    }

    [Theory]
    [InlineData("sub/manifest.json")]
    [InlineData(".gitignore")]
    [InlineData("mods/example.jar")]
    public void Patterns_match_the_whole_relative_path(string path)
    {
        var matcher = new ExcludeMatcher(new[]
        {
            "*.bak",
            ".git/**",
            "manifest.json",
        });

        Assert.False(matcher.IsExcluded(path, out _));
    }

    [Fact]
    public void Matcher_supports_question_mark_and_character_classes()
    {
        var matcher = new ExcludeMatcher(new[] { "mods/?.jar", "config/[ab].toml" });

        Assert.True(matcher.IsExcluded("mods/x.jar", out _));
        Assert.True(matcher.IsExcluded("config/a.toml", out _));
        Assert.True(matcher.IsExcluded("config/b.toml", out _));
        Assert.False(matcher.IsExcluded("config/c.toml", out _));
        Assert.False(matcher.IsExcluded("mods/xy.jar", out _));
    }

    [Fact]
    public void Empty_lines_comments_and_backslash_patterns_are_handled()
    {
        var matcher = new ExcludeMatcher(new[]
        {
            "",
            "   ",
            "# this is a comment",
            @"mods\**\*.jar",
        });

        Assert.Single(matcher.Patterns);
        Assert.Equal("mods/**/*.jar", matcher.Patterns[0]);
        Assert.True(matcher.IsExcluded("mods/a/b.jar", out _));
    }

    [Fact]
    public void Invalid_character_class_is_reported()
    {
        Assert.Throws<ArgumentException>(() => new ExcludeMatcher(new[] { "[z-a]" }));
    }
}
