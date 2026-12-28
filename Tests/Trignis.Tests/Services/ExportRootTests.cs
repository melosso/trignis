using Trignis.Services;
using Xunit;

namespace Trignis.Tests.Services;

/// <summary>
/// The export size limit now uses the template's root rather than a hardcoded directory
/// </summary>
public class ExportRootTests
{
    [Theory]
    // Default template: everything under the fixed prefix is subject to the limit.
    [InlineData("exports/{environment}/{object}/{database}/changes-{timestamp}.json", "exports")]
    [InlineData("exports/{object}/changes.json", "exports")]

    // A custom location must be honoured, not ignored in favour of "exports".
    [InlineData("/var/lib/trignis/dumps/{object}/{timestamp}.json", "/var/lib/trignis/dumps")]
    [InlineData("archive/nested/deep/{timestamp}.json", "archive/nested/deep")]

    // No placeholder at all: the containing directory still bounds the sweep.
    [InlineData("exports/dump.json", "exports")]
    public void DerivesTheFixedPrefixDirectory(string template, string expected)
    {
        Assert.Equal(expected, ExportService.ExportRoot(template));
    }

    [Theory]
    [InlineData("exports/{object}/{timestamp}.json", "Orders")]
    [InlineData("exports/{object}/{timestamp}.json", "sales/Orders")]
    [InlineData("/{object}/{timestamp}.json", "Orders")]
    [InlineData("changes-{object}.json", "Orders")]
    [InlineData("../shared/{object}.json", "Orders")]
    public void FilePath_InsideTheTemplateFolder_IsAccepted(string template, string name) =>
        Assert.Equal(template.Replace("{object}", name).Replace("{timestamp}", "1"), ExportService.ResolveFilePath(template, "1", name, "db", "env"));

    [Theory]
    [InlineData("exports/{object}/{timestamp}.json", "../../etc")]
    [InlineData("exports/{object}/{timestamp}.json", "../exports-other")]
    [InlineData("{object}/{timestamp}.json", "/etc")]
    public void FilePath_OutsideTheTemplateFolder_IsRejected(string template, string name) =>
        Assert.Throws<System.InvalidOperationException>(() => ExportService.ResolveFilePath(template, "1", name, "db", "env"));

    [Theory]
    // A bare filename or a leading placeholder resolves to the working directory: cleanup is skipped.
    [InlineData("{object}-{timestamp}.json")]
    [InlineData("changes.json")]
    public void SkipsCleanupWhenRootWouldBeTheWorkingDirectory(string template)
    {
        Assert.Null(ExportService.ExportRoot(template));
    }
}
