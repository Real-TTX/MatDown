using MatDown.Controls;
using MatDown.Data;
using MatDown.Localization;
using MatDown.Services;

namespace MatDown.Pages.Admin;

/// <summary>The words and choices of the enums the administration pages show (media types, kinds of indexers, post-processing, priorities).</summary>
public static class AdminChoices
{
    public static string Media(MediaType type) => Text.T("Categories.Media." + type);

    public static string Kind(IndexerKind kind) => Text.T("Indexers.Kind." + kind);

    public static string Post(PostProcessing post) => Text.T("Categories.Post." + post);

    public static string Priority(DownloadPriority priority) => Text.T("Categories.Priority." + priority);

    public static List<Choice> MediaTypes() => Enum.GetValues<MediaType>().Select(t => new Choice(t.ToString(), Media(t))).ToList();

    public static List<FilterOption> MediaFilter() => Enum.GetValues<MediaType>().Select(t => new FilterOption(t.ToString().ToLowerInvariant(), Media(t))).ToList();

    public static List<Choice> IndexerKinds() => Enum.GetValues<IndexerKind>().Select(k => new Choice(k.ToString(), Kind(k), Text.T("Indexers.Kind." + k + ".Hint"))).ToList();

    public static List<Choice> PostProcessings()
        => Enum.GetValues<PostProcessing>().Select(p => new Choice(p.ToString(), Post(p), Text.T("Categories.Post." + p + ".Hint"))).ToList();

    public static List<Choice> Priorities()
        => [.. Enum.GetValues<DownloadPriority>().Select(p => new Choice(p.ToString(), Priority(p)))];
}
