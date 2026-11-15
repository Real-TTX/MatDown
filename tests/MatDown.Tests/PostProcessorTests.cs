using System.IO.Compression;
using MatDown.Data;
using MatDown.Services.Downloads;
using MatDown.Services.Downloads.Unpacking;
using MatDown.Services.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace MatDown.Tests;

/// <summary>A test that needs an external tool (par2, 7zz, unrar): it runs where the tool is on the PATH (the Docker image, CI with the tools), else it is skipped.</summary>
public sealed class ToolFactAttribute : FactAttribute
{
    public ToolFactAttribute(string tool)
    {
        if (!OnPath(tool))
        {
            Skip = $"The tool '{tool}' is not installed.";
        }
    }

    public static bool OnPath(string tool)
        => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, tool)) || File.Exists(Path.Combine(dir, tool + ".exe")));
}

/// <summary>The post-processing: what it leaves alone, which files are first volumes, unpacking and deleting the archives.</summary>
public sealed class PostProcessorTests : IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "matdown-post-" + Guid.NewGuid().ToString("N")[..10]);

    public PostProcessorTests() => Directory.CreateDirectory(_work);

    public void Dispose()
    {
        if (Directory.Exists(_work))
        {
            Directory.Delete(_work, recursive: true);
        }
    }

    private JobContext Context(string? password = null) => new()
    {
        JobId = 1,
        Token = Guid.NewGuid(),
        Name = "job",
        Kind = DownloadKind.Http,
        Source = "x",
        Password = password,
        WorkFolder = _work,
        Progress = new JobProgress(1),
        Limiter = new SpeedLimiter(),
        Services = new ServiceCollection().BuildServiceProvider(),
        Settings = new SystemSetting(),
        Cancellation = CancellationToken.None,
        Log = (_, _) => { },
    };

    [Fact]
    public async Task Without_archives_and_par2_nothing_happens_even_without_tools()
    {
        await File.WriteAllTextAsync(Path.Combine(_work, "book.epub"), "epub");
        await PostProcessor.RunAsync(Context(), PostProcessing.Delete, needsRepair: true);
        Assert.Equal(["book.epub"], Directory.GetFiles(_work).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Mode_none_leaves_an_archive_packed()
    {
        await File.WriteAllTextAsync(Path.Combine(_work, "a.zip"), "not even a zip");
        await PostProcessor.RunAsync(Context(), PostProcessing.None, needsRepair: false);
        Assert.True(File.Exists(Path.Combine(_work, "a.zip")));
    }

    [Theory]
    [InlineData("movie.part01.rar", true)]
    [InlineData("movie.part1.rar", true)]
    [InlineData("movie.part001.rar", true)]
    [InlineData("movie.part02.rar", false)]
    [InlineData("movie.rar", true)]
    [InlineData("movie.r00", false)]
    [InlineData("pack.7z", true)]
    [InlineData("pack.7z.001", true)]
    [InlineData("pack.7z.002", false)]
    [InlineData("docs.zip", true)]
    [InlineData("movie.mkv", false)]
    public void First_volumes_are_found(string name, bool first) => Assert.Equal(first, Unpacker.IsFirstVolume(name));

    [Fact]
    public void Deleting_archives_takes_every_volume_of_the_set_and_nothing_else()
    {
        foreach (var name in new[] { "m.part01.rar", "m.part02.rar", "m.part10.rar", "other.part01.rar", "m.mkv", "old.rar", "old.r00", "old.r01", "old.nfo" })
        {
            File.WriteAllText(Path.Combine(_work, name), name);
        }

        var deleted = Unpacker.DeleteArchives(_work, [Path.Combine(_work, "m.part01.rar"), Path.Combine(_work, "old.rar")]);
        Assert.Equal(6, deleted);
        Assert.Equal(["m.mkv", "old.nfo", "other.part01.rar"], Directory.GetFiles(_work).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_missing_tool_with_work_to_do_is_a_worded_error()
    {
        if (ToolFactAttribute.OnPath(ToolPaths.SevenZip))
        {
            return; // the tool is there: the next test covers it
        }

        await File.WriteAllTextAsync(Path.Combine(_work, "a.zip"), "zip");
        var error = await Assert.ThrowsAsync<DownloadException>(() => PostProcessor.RunAsync(Context(), PostProcessing.Unpack, needsRepair: false));
        Assert.Contains("7z", error.Message, StringComparison.Ordinal);
    }

    [ToolFact(ToolPaths.SevenZipClassic)]
    public async Task A_zip_is_unpacked_and_deleted()
    {
        var zip = Path.Combine(_work, "pack.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("inner/readme.txt");
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync("hello");
        }

        await PostProcessor.RunAsync(Context(), PostProcessing.Delete, needsRepair: false);
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(_work, "inner", "readme.txt")));
        Assert.False(File.Exists(zip));
    }
}
