using System.ComponentModel;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace AgentOS.Cli;

internal sealed class AolMcpLibrary
{
    private const string SamplePrefix = "AolSamples/";
    private static readonly string Version = Cli.VersionString();
    private static readonly System.Reflection.Assembly Assembly = typeof(AolMcpLibrary).Assembly;
    private readonly Dictionary<string, Document> _docs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["reference"] = new("reference", ReadResource("AolDocs/aol-reference.md")),
        ["guide"] = new("guide", ReadResource("AolDocs/aol-guide.md")),
    };
    private readonly Dictionary<string, string> _samples = Assembly.GetManifestResourceNames()
        .Where(name => name.StartsWith(SamplePrefix, StringComparison.Ordinal))
        .OrderBy(name => name, StringComparer.Ordinal)
        .ToDictionary(name => name[SamplePrefix.Length..].Replace('\\', '/'), StringComparer.Ordinal);

    [Description("List section IDs and titles in the bundled AOL reference or guide.")]
    public SectionList ListSections([Description("reference or guide")] string document)
    {
        var doc = GetDocument(document);
        return new(Version, doc.Name, doc.Sections.Select(s => s.Info).ToArray());
    }

    [Description("Read the exact bundled Markdown for an AOL reference or guide section, or the whole document.")]
    public DocumentText ReadSection(
        [Description("reference or guide")] string document,
        [Description("Section ID from aol_list_sections; omit for the entire document.")] string? section = null)
    {
        var doc = GetDocument(document);
        return new(Version, doc.Name, section, section is null ? doc.Text : doc.Read(section));
    }

    [Description("Find sections with a literal, case-insensitive match in the bundled AOL reference and guide.")]
    public SearchResults Search([Description("A word or phrase to look for.")] string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new McpException("Pass a non-empty search query.");
        var hits = _docs.Values.SelectMany(doc => doc.Search(query)).ToArray();
        return new(Version, hits);
    }

    [Description("Explain an AOL diagnostic code with the cause, fix and examples from the bundled reference.")]
    public DocumentText ExplainError([Description("A diagnostic code, such as AOL2001.")] string code)
    {
        if (!Regex.IsMatch(code, @"\AAOL[123][0-9]{3}\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new McpException("Use an AOL diagnostic code, such as AOL2001.");
        return ReadSection("reference", code.ToLowerInvariant());
    }

    [Description("List the AOL samples built into this aos version.")]
    public SampleList ListSamples() => new(Version, _samples.Keys.ToArray());

    [Description("Read the exact text of a bundled AOL sample.")]
    public SampleText ReadSample([Description("Sample path from aol_list_samples.")] string sample)
    {
        if (!_samples.TryGetValue(sample, out var resource))
            throw new McpException("Unknown sample. Use aol_list_samples for the available names.");
        return new(Version, sample, ReadResource(resource));
    }

    private Document GetDocument(string document) => _docs.TryGetValue(document, out var doc)
        ? doc : throw new McpException("Choose the reference or guide.");

    private static string ReadResource(string resource)
    {
        using var stream = Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Missing embedded AOL content: {resource}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public sealed record SectionInfo(string Id, string Title, int Level);
    public sealed record SectionList(string AosVersion, string Document, SectionInfo[] Sections);
    public sealed record DocumentText(string AosVersion, string Document, string? Section, string Text);
    public sealed record SearchHit(string Document, string Section, string Title);
    public sealed record SearchResults(string AosVersion, SearchHit[] Matches);
    public sealed record SampleList(string AosVersion, string[] Samples);
    public sealed record SampleText(string AosVersion, string Sample, string Text);

    private sealed class Document(string name, string text)
    {
        public string Name { get; } = name;
        public string Text { get; } = text;
        public Section[] Sections { get; } = Index(text);

        public string Read(string id)
        {
            var index = Array.FindIndex(Sections, section => section.Info.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                throw new McpException("Unknown section. Use aol_list_sections for the available IDs.");
            var section = Sections[index];
            var next = Array.FindIndex(Sections, index + 1, s => s.Info.Level <= section.Info.Level);
            return Text[section.Start..(next < 0 ? Text.Length : Sections[next].Start)];
        }

        public IEnumerable<SearchHit> Search(string query)
        {
            for (var i = 0; i < Sections.Length; i++)
            {
                var (info, start) = Sections[i];
                var end = i + 1 < Sections.Length ? Sections[i + 1].Start : Text.Length;
                if (Text.AsSpan(start, end - start).Contains(query.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    yield return new(Name, info.Id, info.Title);
            }
        }

        private static Section[] Index(string text)
        {
            var sections = new List<Section>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            char fence = '\0';
            var fenceLength = 0;
            // Index offsets in the original text so reads keep all whitespace and line endings.
            foreach (Match line in Regex.Matches(text, @"^.*$", RegexOptions.Multiline))
            {
                var trimmed = line.Value.Trim();
                if (trimmed.Length >= 3 && trimmed[0] is '`' or '~')
                {
                    var length = 1;
                    while (length < trimmed.Length && trimmed[length] == trimmed[0])
                        length++;
                    if (fence == '\0' && length >= 3)
                        (fence, fenceLength) = (trimmed[0], length);
                    else if (trimmed[0] == fence && length >= fenceLength && length == trimmed.Length)
                        fence = '\0';
                    continue;
                }
                if (fence != '\0')
                    continue;
                var heading = Regex.Match(line.Value, @"^ {0,3}(#{1,6})[ \t]+(.+?)\s*$");
                if (!heading.Success)
                    continue;
                var title = heading.Groups[2].Value;
                var slug = Regex.Replace(title.ToLowerInvariant(), @"[^\p{L}\p{N}]+", "-").Trim('-');
                var id = slug;
                for (var suffix = 2; !ids.Add(id); suffix++)
                    id = $"{slug}-{suffix}";
                sections.Add(new(new(id, title, heading.Groups[1].Length), line.Index));
            }
            return sections.ToArray();
        }
    }

    private sealed record Section(SectionInfo Info, int Start);
}
