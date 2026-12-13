using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Trignis.Tests;

public class WebUiMarkupTests
{
    private static readonly string UiRoot = Path.Combine(AppContext.BaseDirectory, "ui");
    private static readonly string ScriptRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot", "js");

    private static string[] Templates() => Directory.GetFiles(UiRoot, "*.html", SearchOption.AllDirectories);

    private static string[] TemplatesAndViewScripts() => [.. Templates(), .. Directory.GetFiles(Path.Combine(ScriptRoot, "views"), "*.js")];

    [Fact]
    public void Templates_HaveNoInlineScripts()
    {
        var inline = Templates()
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"<script(?![^>]*\bsrc=)[^>]*>").Select(m => $"{Path.GetFileName(f)}: {m.Value}"))
            .ToList();

        Assert.Empty(inline);
    }

    [Fact]
    public void Templates_HaveNoInlineEventHandlers()
    {
        var handlers = TemplatesAndViewScripts()
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"\son[a-z]+\s*=\s*[""']").Select(m => $"{Path.GetFileName(f)}:{m.Value}"))
            .ToList();

        Assert.Empty(handlers);
    }

    [Fact]
    public void DelegatedHandlers_NameDefinedFunctions()
    {
        var scripts = string.Join("\n", Directory.GetFiles(ScriptRoot, "*.js", SearchOption.AllDirectories).Select(File.ReadAllText));
        var missing = TemplatesAndViewScripts()
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"data-(?:click|change|input|enter)=""([A-Za-z_]\w*)""").Select(m => m.Groups[1].Value))
            .Distinct()
            .Where(name => !Regex.IsMatch(scripts, $@"\bfunction {name}\("))
            .ToList();

        Assert.Empty(missing);
    }
}
