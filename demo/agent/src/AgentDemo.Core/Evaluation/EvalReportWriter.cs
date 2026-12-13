using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AgentDemo.Core.Evaluation;

/// <summary>Saves and shows evaluation reports (chapter 19, reports).</summary>
public static class EvalReportWriter
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Writes the report as indented JSON (camelCase property names, enums as camelCase text, non-ASCII not escaped, UTF-8 without BOM),
    /// creating the directory. The object has the report's properties and also <c>passRate</c>. An existing file is replaced.
    /// </summary>
    public static void WriteJson(EvalReport report, string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string json = JsonSerializer.Serialize(report, SerializerOptions);
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }

    /// <summary>Reads a report written by <see cref="WriteJson"/>; a broken file throws <see cref="InvalidDataException"/> with the path.</summary>
    public static EvalReport ReadJson(string path)
    {
        string json = File.ReadAllText(path);
        try
        {
            EvalReport? report = JsonSerializer.Deserialize<EvalReport>(json, SerializerOptions);
            if (report is null)
            {
                throw new InvalidDataException($"评估报告损坏：{path}：反序列化结果为 null");
            }

            return report;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"评估报告损坏：{path}：{exception.Message}", exception);
        }
    }

    /// <summary>
    /// A text table, lines separated by <c>\n</c>. First line: the headers <c>用例 | 通过 | 轨迹 | 相似度 | 评审分 | 耗时ms | token</c>
    /// (columns separated by <c> | </c>, each column except the last padded with spaces on the right to the width of its widest cell, header
    /// included; width counts a character above U+2E80 as 2 columns and every other character as 1). One line per case: the id; <c>是</c> or <c>否</c>; the trajectory as <c>是</c>, <c>否</c> or <c>-</c>
    /// (null); similarity with two decimals or <c>-</c>; the judge score, <c>-</c> when there is none, or <c>judge_error</c>; the duration;
    /// the sum of prompt and completion tokens. The last line: <c>通过率 &lt;passed&gt;/&lt;total&gt; = &lt;percent with one decimal&gt;%</c>.
    /// </summary>
    public static string RenderTable(EvalReport report)
    {
        string[] headers = ["用例", "通过", "轨迹", "相似度", "评审分", "耗时ms", "token"];
        List<string[]> rows = [];
        foreach (CaseResult caseResult in report.Cases)
        {
            string passedText = caseResult.Passed ? "是" : "否";
            string trajectory = caseResult.TrajectoryOk is null ? "-" : (caseResult.TrajectoryOk.Value ? "是" : "否");
            string similarity = caseResult.Similarity is null
                ? "-"
                : caseResult.Similarity.Value.ToString("F2", CultureInfo.InvariantCulture);
            string judgeScore;
            if (caseResult.JudgeStatus == JudgeStatuses.Error)
            {
                judgeScore = JudgeStatuses.Error;
            }
            else
            {
                judgeScore = caseResult.JudgeScore is null ? "-" : caseResult.JudgeScore.Value.ToString(CultureInfo.InvariantCulture);
            }

            string duration = caseResult.DurationMs.ToString(CultureInfo.InvariantCulture);
            string tokens = (caseResult.PromptTokens + caseResult.CompletionTokens).ToString(CultureInfo.InvariantCulture);
            rows.Add([caseResult.Id, passedText, trajectory, similarity, judgeScore, duration, tokens]);
        }

        int columnCount = headers.Length;
        int[] widths = new int[columnCount];
        for (int column = 0; column < columnCount; column++)
        {
            widths[column] = DisplayWidth(headers[column]);
            foreach (string[] row in rows)
            {
                widths[column] = Math.Max(widths[column], DisplayWidth(row[column]));
            }
        }

        List<string> lines = [];
        lines.Add(FormatRow(headers, widths));
        foreach (string[] row in rows)
        {
            lines.Add(FormatRow(row, widths));
        }

        int total = report.Cases.Count;
        int passed = report.Cases.Count(caseResult => caseResult.Passed);
        double percent = total == 0 ? 0.0 : (double)passed / total * 100;
        lines.Add($"通过率 {passed}/{total} = {percent.ToString("F1", CultureInfo.InvariantCulture)}%");
        return string.Join("\n", lines);
    }

    private static int DisplayWidth(string text)
    {
        int width = 0;
        foreach (char character in text)
        {
            width += character > 0x2E80 ? 2 : 1;
        }

        return width;
    }

    private static string FormatRow(string[] cells, int[] widths)
    {
        StringBuilder builder = new();
        for (int column = 0; column < cells.Length; column++)
        {
            if (column > 0)
            {
                builder.Append(" | ");
            }

            builder.Append(cells[column]);
            bool isLastColumn = column == cells.Length - 1;
            if (!isLastColumn)
            {
                int padding = widths[column] - DisplayWidth(cells[column]);
                builder.Append(' ', padding);
            }
        }

        return builder.ToString();
    }
}

/// <summary>Compares a report with an earlier one of the same set (chapter 19, A/B tests and drift).</summary>
public static class BaselineComparer
{
    /// <summary>
    /// <c>Regressed</c> is true when <c>baseline pass rate − current pass rate &gt; threshold</c> (strictly; a drop of exactly the threshold is no
    /// regression; compare with a tolerance of 1e-9). <c>PassRateDelta</c> is current minus baseline. A case in both reports is worsened when it
    /// passed in the baseline and fails now, or when its similarity (both not null) fell by more than the threshold; improved when it failed
    /// in the baseline and passes now. Cases that are only in one report are neither. Case ids in the lists keep the order of the current report.
    /// </summary>
    public static BaselineComparison Compare(EvalReport baseline, EvalReport current, double threshold)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);

        double passRateDelta = current.PassRate - baseline.PassRate;
        bool regressed = baseline.PassRate - current.PassRate > threshold + 1e-9;

        Dictionary<string, CaseResult> baselineMap = [];
        foreach (CaseResult caseResult in baseline.Cases)
        {
            if (!baselineMap.ContainsKey(caseResult.Id))
            {
                baselineMap[caseResult.Id] = caseResult;
            }
        }

        List<string> worsenedCases = [];
        List<string> improvedCases = [];
        foreach (CaseResult currentCase in current.Cases)
        {
            if (baselineMap.TryGetValue(currentCase.Id, out CaseResult? baselineCase))
            {
                if (baselineCase.Passed && !currentCase.Passed)
                {
                    worsenedCases.Add(currentCase.Id);
                }
                else if (!baselineCase.Passed && currentCase.Passed)
                {
                    improvedCases.Add(currentCase.Id);
                }

                if (baselineCase.Similarity is not null && currentCase.Similarity is not null
                    && baselineCase.Similarity.Value - currentCase.Similarity.Value > threshold + 1e-9)
                {
                    if (!worsenedCases.Contains(currentCase.Id))
                    {
                        worsenedCases.Add(currentCase.Id);
                    }
                }
            }
        }

        return new BaselineComparison(regressed, passRateDelta, worsenedCases, improvedCases);
    }
}
