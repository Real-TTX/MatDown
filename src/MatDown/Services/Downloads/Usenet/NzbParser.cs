using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MatDown.Services.Downloads.Usenet;

/// <summary>An NZB file: its files with their segments (articles) and the meta values of its head (password, title, category).</summary>
public sealed record NzbDocument(IReadOnlyList<NzbFile> Files, IReadOnlyDictionary<string, string> Meta)
{
    public long TotalBytes => Files.Sum(f => f.Bytes);
}

public sealed record NzbFile(string Subject, string FileName, string? Poster, DateTime? Date, IReadOnlyList<string> Groups, IReadOnlyList<NzbSegment> Segments)
{
    public long Bytes => Segments.Sum(s => s.Bytes);

    /// <summary>A par2 file (an index or recovery volumes).</summary>
    public bool IsPar2 => FileName.EndsWith(".par2", StringComparison.OrdinalIgnoreCase);

    /// <summary>A recovery volume of par2 (<c>name.vol03+04.par2</c>): only needed when articles are missing.</summary>
    public bool IsRecoveryVolume => IsPar2 && NzbParser.RecoveryBlocks(FileName) is not null;
}

public sealed record NzbSegment(int Number, long Bytes, string MessageId);

/// <summary>
/// Reads NZB files (the format of newzbin, used by every indexer): the meta values of the head, and per file its subject, poster, date, groups and segments.
/// The name of a file comes from its subject: the part in quotes (<c>[1/8] - "movie.part01.rar" yEnc (1/50)</c>), else a name with an extension before
/// <c>yEnc</c>, else the cleaned subject. External entities and DTDs are never resolved (XXE).
/// </summary>
public static partial class NzbParser
{
    private const string Namespace = "http://www.newzbin.com/DTD/2003/nzb";

    [GeneratedRegex("\"([^\"]+)\"")]
    private static partial Regex QuotedRegex();

    [GeneratedRegex(@"([^\s\\/:*?<>|]+\.[A-Za-z0-9]{1,6}(?:\.\d{1,4})?)\s*(?:\(\d+/\d+\)\s*)?yEnc", RegexOptions.IgnoreCase)]
    private static partial Regex YencNameRegex();

    [GeneratedRegex(@"\.vol\d+[+-](\d+)\.par2$", RegexOptions.IgnoreCase)]
    private static partial Regex RecoveryRegex();

    /// <summary>Reads an NZB; throws <see cref="FormatException"/> with a sentence when it is none.</summary>
    public static NzbDocument Parse(Stream stream)
    {
        XDocument document;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreProcessingInstructions = true,
                MaxCharactersFromEntities = 0,
                Async = false,
            };
            using var reader = XmlReader.Create(stream, settings);
            document = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new FormatException($"The file is no valid NZB (line {ex.LineNumber}: {ex.Message.Split('.')[0]}).", ex);
        }

        var root = document.Root;
        if (root is null || root.Name.LocalName != "nzb")
        {
            throw new FormatException("The file is no NZB (it has no <nzb> element).");
        }

        XName N(string local) => root.Name.Namespace == XNamespace.None ? local : XName.Get(local, root.Name.NamespaceName);

        var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in root.Element(N("head"))?.Elements(N("meta")) ?? [])
        {
            var type = (string?)m.Attribute("type");
            var value = m.Value.Trim();
            if (!string.IsNullOrWhiteSpace(type) && value.Length > 0)
            {
                meta.TryAdd(type.Trim(), value);
            }
        }

        var files = new List<NzbFile>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in root.Elements(N("file")))
        {
            var subject = ((string?)f.Attribute("subject") ?? string.Empty).Trim();
            var segments = new List<NzbSegment>();
            foreach (var s in f.Element(N("segments"))?.Elements(N("segment")) ?? [])
            {
                var id = s.Value.Trim().Trim('<', '>');
                if (id.Length == 0)
                {
                    continue;
                }

                var number = int.TryParse((string?)s.Attribute("number"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : segments.Count + 1;
                var bytes = long.TryParse((string?)s.Attribute("bytes"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? Math.Max(0, b) : 0;
                segments.Add(new NzbSegment(number, bytes, id));
            }

            if (segments.Count == 0)
            {
                continue;
            }

            // a segment listed twice is downloaded once
            segments = segments.GroupBy(s => s.Number).Select(g => g.First()).OrderBy(s => s.Number).ToList();
            var groups = f.Element(N("groups"))?.Elements(N("group")).Select(g => g.Value.Trim()).Where(g => g.Length > 0).ToList() ?? [];
            DateTime? date = long.TryParse((string?)f.Attribute("date"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix) && unix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
                : null;
            var name = Unique(FileNameOf(subject, files.Count + 1), names);
            files.Add(new NzbFile(subject, name, (string?)f.Attribute("poster"), date, groups, segments));
        }

        return new NzbDocument(files, meta);
    }

    /// <summary>The name of a file from the subject of its posts (see the class); <paramref name="index"/> names a file whose subject says nothing.</summary>
    public static string FileNameOf(string subject, int index)
    {
        var quoted = QuotedRegex().Match(subject);
        if (quoted.Success && FileNames.Clean(quoted.Groups[1].Value) is { } fromQuotes)
        {
            return fromQuotes;
        }

        var yenc = YencNameRegex().Match(subject);
        if (yenc.Success && FileNames.Clean(yenc.Groups[1].Value) is { } fromYenc)
        {
            return fromYenc;
        }

        var cleaned = FileNames.Clean(Regex.Replace(subject, @"\(\d+/\d+\)|yEnc", string.Empty, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)).Trim());
        return cleaned ?? $"file{index:000}";
    }

    /// <summary>The number of recovery blocks of a par2 volume by its name (<c>x.vol07+08.par2</c> → 8); null for any other file.</summary>
    public static int? RecoveryBlocks(string fileName)
    {
        var m = RecoveryRegex().Match(fileName);
        return m.Success && int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var blocks) ? blocks : null;
    }

    private static string Unique(string name, HashSet<string> taken)
    {
        if (taken.Add(name))
        {
            return name;
        }

        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 2; ; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (taken.Add(candidate))
            {
                return candidate;
            }
        }
    }
}
