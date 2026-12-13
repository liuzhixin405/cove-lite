namespace AgentDemo.Core.Rag;

/// <summary>
/// Cuts a document into chunks (chapter 14, chunking). The text is first split at Markdown headings (<c>#</c> to <c>######</c>)
/// into sections, a section into paragraphs (separated by blank lines). Within a section a chunk is built like this: it starts
/// with the last <c>overlap</c> characters of the chunk before it (all of it when it is shorter; nothing for the first chunk of a
/// section), followed directly
/// by paragraphs, each after the first joined by <see cref="ParagraphSeparator"/>. A paragraph is added to the current chunk
/// when the chunk stays within <c>chunkSize</c> characters; otherwise the chunk is finished and the paragraph starts a new
/// one. A paragraph that does not even fit into a new chunk (the overlap plus the paragraph is longer than
/// <c>chunkSize</c>) is cut by characters: each piece fills a chunk up to <c>chunkSize</c>, the next chunk starts with the overlap
/// and continues the paragraph with no separator. So no chunk is longer than <c>chunkSize</c>, overlap included. Sections do
/// not overlap.
/// </summary>
public sealed class Chunker
{
    /// <summary>The separator between paragraphs inside a chunk.</summary>
    public const string ParagraphSeparator = "\n\n";
    private readonly int chunkSize;
    private readonly int overlap;

    private sealed record Section(string HeadingPath, IReadOnlyList<string> Paragraphs);

    /// <summary>The separator between headings in a heading path.</summary>
    public const string HeadingSeparator = " > ";

    /// <summary>
    /// Creates the chunker. <paramref name="chunkSize"/> below 2, a negative <paramref name="overlap"/> or
    /// <c>overlap &gt;= chunkSize</c> throws <see cref="ArgumentException"/>.
    /// </summary>
    public Chunker(int chunkSize, int overlap)
    {
        if (chunkSize < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(chunkSize), chunkSize, "Chunk size must be at least 2.");
        }

        if (overlap < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(overlap), overlap, "Overlap must not be negative.");
        }

        if (overlap >= chunkSize)
        {
            throw new ArgumentOutOfRangeException(nameof(overlap), overlap, "Overlap must be less than chunk size.");
        }

        this.chunkSize = chunkSize;
        this.overlap = overlap;
    }

    /// <summary>
    /// Splits the document. Line endings (<c>\r\n</c>, <c>\r</c>) are first turned into <c>\n</c>. Each paragraph is trimmed;
    /// empty ones are dropped. A heading line is not part of any chunk: it sets the heading path of the sections below it
    /// (a heading of level n replaces the headings of level n and deeper; the path joins the headings with
    /// <see cref="HeadingSeparator"/>; text before the first heading has an empty path). A section without text gives no
    /// chunk. Chunk <c>Index</c> counts from 0 over the whole document and the id is <c>&lt;RelativePath&gt;#&lt;Index&gt;</c>.
    /// An empty document gives an empty list.
    /// </summary>
    public IReadOnlyList<Chunk> Split(SourceDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        string normalizedText = document.Text.Replace("\r\n", "\n").Replace("\r", "\n");
        List<Section> sections = SplitIntoSections(normalizedText);
        List<Chunk> chunks = [];
        int chunkIndex = 0;

        foreach (Section section in sections)
        {
            List<string> chunkTexts = SplitSection(section.Paragraphs);
            foreach (string chunkText in chunkTexts)
            {
                chunks.Add(new Chunk(
                    $"{document.RelativePath}#{chunkIndex}",
                    document.RelativePath,
                    chunkText,
                    section.HeadingPath,
                    document.LastModified,
                    chunkIndex));
                chunkIndex++;
            }
        }

        return chunks;
    }

    private static bool IsHeadingLine(string line, out int level, out string headingText)
    {
        level = 0;
        headingText = string.Empty;
        string trimmed = line.TrimStart();
        int hashCount = 0;
        while (hashCount < trimmed.Length && trimmed[hashCount] == '#' && hashCount < 6)
        {
            hashCount++;
        }

        if (hashCount == 0 || hashCount == trimmed.Length || trimmed[hashCount] != ' ')
        {
            return false;
        }

        level = hashCount;
        headingText = trimmed[hashCount..].Trim();
        return true;
    }

    private List<Section> SplitIntoSections(string text)
    {
        List<Section> sections = [];
        List<(int Level, string Text)> headingStack = [];
        List<string> currentParagraphLines = [];
        string currentHeadingPath = string.Empty;

        void FlushParagraph()
        {
            string paragraph = string.Join("\n", currentParagraphLines).Trim();
            if (paragraph.Length > 0)
            {
                sections.Add(new Section(currentHeadingPath, [paragraph]));
            }
            currentParagraphLines = [];
        }

        foreach (string line in text.Split('\n'))
        {
            if (IsHeadingLine(line, out int level, out string headingText))
            {
                FlushParagraph();
                headingStack.RemoveAll(entry => entry.Level >= level);
                headingStack.Add((level, headingText));
                currentHeadingPath = string.Join(HeadingSeparator, headingStack.Select(entry => entry.Text));
            }
            else if (string.IsNullOrWhiteSpace(line))
            {
                FlushParagraph();
            }
            else
            {
                currentParagraphLines.Add(line);
            }
        }

        FlushParagraph();
        List<Section> mergedSections = [];
        foreach (Section section in sections)
        {
            if (mergedSections.Count > 0 && mergedSections[^1].HeadingPath == section.HeadingPath)
            {
                List<string> mergedParagraphs = [.. mergedSections[^1].Paragraphs, .. section.Paragraphs];
                mergedSections[^1] = new Section(section.HeadingPath, mergedParagraphs);
            }
            else
            {
                mergedSections.Add(section);
            }
        }
        return mergedSections;
    }

    /// <summary>
    /// The start of the chunk after <paramref name="finishedChunk"/>: its last <c>overlap</c> characters, or all of it when it is
    /// shorter than that.
    /// </summary>
    private string OverlapOf(string finishedChunk)
    {
        var length = Math.Min(overlap, finishedChunk.Length);
        return finishedChunk[^length..];
    }

    private List<string> SplitSection(IReadOnlyList<string> paragraphs)
    {
        List<string> chunks = [];
        string current = string.Empty;
        bool hasContent = false;

        foreach (string paragraph in paragraphs)
        {
            int remaining = paragraph.Length;
            int offset = 0;

            while (remaining > 0)
            {
                if (!hasContent)
                {
                    int available = chunkSize - current.Length;
                    if (remaining <= available)
                    {
                        current += paragraph[offset..];
                        hasContent = true;
                        break;
                    }
                    current += paragraph[offset..(offset + available)];
                    chunks.Add(current);
                    current = OverlapOf(current);
                    offset += available;
                    remaining -= available;
                }
                else
                {
                    int separatorLength = ParagraphSeparator.Length;
                    if (current.Length + separatorLength + remaining <= chunkSize)
                    {
                        current += ParagraphSeparator + paragraph[offset..];
                        break;
                    }
                    chunks.Add(current);
                    current = OverlapOf(current);
                    hasContent = false;
                }
            }
        }

        if (hasContent)
        {
            chunks.Add(current);
        }

        return chunks;
    }
}
