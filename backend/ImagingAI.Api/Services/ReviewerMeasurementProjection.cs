using System.Globalization;
using System.Text.RegularExpressions;
using ImagingAI.Api.Models;

namespace ImagingAI.Api.Services;

internal sealed class ReviewerMeasurementProjection(ReviewerOcrSourceIndex index)
{
    internal sealed record Measurement(string Item, string Value, string Unit, ReviewOcrSourceDto ValueBlock,
        IReadOnlyList<ReviewOcrSourceDto> Blocks)
    {
        public string Key(Guid attempt) => $"measurement:{attempt:N}:{ValueBlock.Page}:{ValueBlock.BlockId}:{Label(Item)}";
    }

    internal sealed record PressureRow(ReviewOcrSourceDto Time, ReviewOcrSourceDto Sys,
        ReviewOcrSourceDto Dias, ReviewOcrSourceDto Hr);

    private sealed record Line(ReviewOcrSourceDto[] Blocks);

    private const string ScalarPattern = @"[+-]?\d+(?:\.\d+)?";
    private const string NumberPattern = ScalarPattern + @"(?:/\d+(?:\.\d+)?){0,2}";
    private const string UnitPattern = @"[\p{L}%µμ°][\p{L}\p{N}%µμ°/·^._-]*(?:[ \t]+[\p{L}\p{N}%µμ°/·^._-]+)?";
    private const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Number = new("^" + NumberPattern + "$", MatchOptions);
    private static readonly Regex Scalar = new("^" + ScalarPattern + "$", MatchOptions);
    private static readonly Regex Unit = new("^" + UnitPattern + "$", MatchOptions);
    private static readonly Regex ValueAndUnit = new($@"^(?<value>{NumberPattern})\s*(?<unit>{UnitPattern})$", MatchOptions);
    private static readonly Regex Time = new(@"^\d{1,2}:\d{2}(?::\d{2})?$", MatchOptions);
    private static readonly Regex ItemLabel = new(@"^[\p{L}][\p{L}\p{N} %µμ°/()._\-]{0,79}$", MatchOptions);
    private static readonly Regex EmptyValue = new(@"^(?:null|n/?a|none|[-—–]+|未記載|未測量|無資料)$", MatchOptions);
    private static readonly Regex Aggregate = new(@"\b(?:min(?:imum)?|max(?:imum)?|range[ds]?|between|ranging|varie[ds]|throughout|serial)\b|最大|最小|最高|最低|範圍|介於|多筆|全段|各次|波動", MatchOptions);
    private static readonly Regex NumericRange = new(@"\d+\s*(?:[~～–—-]|\bto\b|至)\s*\d+", MatchOptions);
    private static readonly Regex MeasurementContext = new(@"(?:\b(?:BP|HR|SpO2|blood pressure|heart rate|mmHg|BPM)\b|血壓|心率|心跳|血氧)", MatchOptions);
    private static readonly Regex PressureContext = new(@"\b(?:BP|blood pressure|mmHg|systolic|diastolic)\b|血壓|收縮壓|舒張壓", MatchOptions);
    private static readonly Regex HeartRateContext = new(@"\b(?:HR|heart rate|BPM)\b|心率|心跳", MatchOptions);
    private static readonly Regex PressureRange = new(
        @"^(?:Pressure Summary(?:\s*\(mmHg\))?(?:\s*:\s*|\s+))?(?<column>systolic(?:\s+(?:BP|blood pressure))?|sys|收縮壓|diastolic(?:\s+(?:BP|blood pressure))?|dias|舒張壓|heart rate|HR|心率|心跳)(?:\s*(?:range|範圍))?\s*:?\s*(?<low>\d+(?:\.\d+)?)\s*(?:[~–—-]|至|\bto\b)\s*(?<high>\d+(?:\.\d+)?)\s*(?<unit>mmHg|BPM)$",
        MatchOptions);
    private static readonly Regex MultiMeasurement = new(@"\b(?:(?:BP|HR|SpO2)\s*[:=]?\s*)?\d+(?:/\d+){0,2}(?:\s*(?:mmHg|BPM|%))?\s*(?:,|、|;|及|和|\band\b)\s*\d+(?:/\d+){0,2}", MatchOptions);

    public List<Measurement> Local { get; } = [];
    public List<PressureRow> PressureRows { get; } = [];
    public bool HasCardiacLayout { get; private set; }
    public bool PressureRowsComplete { get; private set; } = true;

    public void ReadLocal()
    {
        foreach (var page in index.Blocks.GroupBy(block => block.Page).OrderBy(page => page.Key))
        {
            var lines = Lines(page);
            var vital = Array.FindIndex(lines, line => line.Blocks.Any(block => Label(block.Text) == "VITAL SIGNS"));
            var pressure = Array.FindIndex(lines, line => line.Blocks.Any(block => Label(block.Text) is "PRESSURE SUMMARY (MMHG)" or "PRESSURE SUMMARY"));
            if (vital < 0 || pressure <= vital) continue;

            var header = Array.FindIndex(lines, vital + 1, pressure - vital - 1, line =>
                Columns(line, "TIME", "SPO2", "HR", "BP") is not null);
            if (header < 0 || Columns(lines[header], "TIME", "SPO2", "HR", "BP") is not { } columns) continue;
            HasCardiacLayout = true;

            foreach (var line in lines.Take(vital))
            {
                foreach (var (name, unit) in new[] { ("Height", "cm"), ("Weight", "kg"), ("BSA", "m²") })
                    if (ReadPair(line, name) is { } measurement && SameUnit(unit, measurement.Unit)) Local.Add(measurement);
            }

            var vitalColumns = new[] { ("SpO2", "%"), ("HR", "BPM"), ("BP", "mmHg") };
            var unitsRow = Array.FindIndex(lines, header + 1, pressure - header - 1, line =>
                vitalColumns.All(column => Cell(line, columns[Label(column.Item1)]) is { } cell && SameUnit(cell.Text, column.Item2)));
            if (unitsRow >= 0)
            {
                foreach (var line in lines[(unitsRow + 1)..pressure])
                {
                    if (Cell(line, columns["TIME"]) is not { } time || !Time.IsMatch(time.Text)) continue;
                    foreach (var (name, unit) in vitalColumns)
                    {
                        var column = columns[Label(name)];
                        var value = Cell(line, column);
                        if (value is null || !(name == "BP" ? Number : Scalar).IsMatch(value.Text)) continue;
                        var unitBlock = Cell(lines[unitsRow], column)!;
                        Local.Add(new(name, value.Text, CleanUnit(unitBlock.Text), value, [column.Header, unitBlock, time, value]));
                    }
                }
            }

            ReadPressureRows(lines[(pressure + 1)..]);
        }
    }

    private void ReadPressureRows(Line[] lines)
    {
        var header = Array.FindIndex(lines, line => Columns(line, "TIME", "SITE", "SYS", "DIAS", "HR") is not null);
        if (header < 0 || Columns(lines[header], "TIME", "SITE", "SYS", "DIAS", "HR") is not { } columns)
        {
            PressureRowsComplete = false;
            return;
        }

        var first = PressureRows.Count;
        foreach (var line in lines.Skip(header + 1))
        {
            if (Cell(line, columns["TIME"]) is not { } time || !Time.IsMatch(time.Text))
            {
                if (PressureRows.Count > first) break;
                continue;
            }
            var sys = NumericCell(line, columns["SYS"]);
            var dias = NumericCell(line, columns["DIAS"]);
            var hr = NumericCell(line, columns["HR"]);
            if (sys is null || dias is null || hr is null)
            {
                PressureRowsComplete = false;
                continue;
            }
            PressureRows.Add(new(time, sys, dias, hr));
        }
        if (PressureRows.Count == first) PressureRowsComplete = false;
    }

    public (string Note, ReviewOcrSourceDto[] Blocks) CompareAggregate(string claim, IReadOnlyList<ReviewOcrSourceDto> citations)
    {
        const string insufficient = "來源證據不足，請人工核對完整表格";
        var bloodPressure = PressureContext.IsMatch(claim);
        var heartRate = HeartRateContext.IsMatch(claim);
        if (PressureRows.Count == 0 || (!bloodPressure && !heartRate)) return (insufficient, []);

        var values = PressureRows.SelectMany(row => new[] { row.Sys, row.Dias, row.Hr }).ToArray();
        var comparisonBlocks = values.Concat(PressureRows.Select(row => row.Time)).ToArray();
        if (PressureRows.Select(row => row.Time.Page).Distinct().Skip(1).Any())
            return ($"{insufficient}。報告有多頁壓力資料列，須先核對各表適用範圍。", comparisonBlocks);

        var cited = citations.Select(block => (block.Page, block.BlockId)).ToHashSet();
        var covered = PressureRows.Count(row => (!bloodPressure ||
                cited.Contains((row.Sys.Page, row.Sys.BlockId)) && cited.Contains((row.Dias.Page, row.Dias.BlockId))) &&
            (!heartRate || cited.Contains((row.Hr.Page, row.Hr.BlockId))));
        var completeness = PressureRowsComplete ? "" : "，部分 OCR 資料列不完整";
        var minDias = PressureRows.Min(row => ReadNumber(row.Dias.Text));
        var minHr = PressureRows.Min(row => ReadNumber(row.Hr.Text));
        return ($"{insufficient}。地端可辨識 {PressureRows.Count} 列，引用完整涵蓋 {covered} 列{completeness}；其中舒張欄最低 {minDias:G} mmHg，HR 欄最低 {minHr:G} BPM。",
            comparisonBlocks);
    }

    internal bool SupportsPressureRanges(string claim, IReadOnlyList<ReviewOcrSourceDto> comparison)
    {
        if (!PressureRowsComplete || PressureRows.Count == 0 ||
            PressureRows.Select(row => row.Time.Page).Distinct().Skip(1).Any()) return false;

        var blocks = comparison.Select(block => (block.Page, block.BlockId)).ToHashSet();
        if (PressureRows.SelectMany(row => new[] { row.Time, row.Sys, row.Dias, row.Hr })
            .Any(block => !blocks.Contains((block.Page, block.BlockId)))) return false;

        var normalized = claim.Normalize(System.Text.NormalizationForm.FormKC).Trim().TrimEnd('。', '.');
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var clause in normalized.Split([',', ';', '、', '\n']))
        {
            var match = PressureRange.Match(clause.Trim());
            if (!match.Success) return false;
            var column = Label(match.Groups["column"].Value);
            var kind = column switch
            {
                "收縮壓" or "SYS" => "SYS",
                "舒張壓" or "DIAS" => "DIAS",
                "HR" or "HEART RATE" or "心率" or "心跳" => "HR",
                _ when column.StartsWith("SYSTOLIC", StringComparison.Ordinal) => "SYS",
                _ => "DIAS"
            };
            if (!seen.Add(kind) || !SameUnit(match.Groups["unit"].Value, kind == "HR" ? "BPM" : "mmHg"))
                return false;
            var values = PressureRows.Select(row => ReadNumber(kind switch
            {
                "SYS" => row.Sys.Text,
                "DIAS" => row.Dias.Text,
                _ => row.Hr.Text
            }));
            if (!decimal.TryParse(match.Groups["low"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var low) ||
                !decimal.TryParse(match.Groups["high"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var high) ||
                values.Min() != low || values.Max() != high) return false;
        }
        return seen.Count > 0;
    }

    public Measurement? ReadCitedMeasurement(string item, string value, string unit, IReadOnlyList<ReviewOcrSourceDto> sources)
    {
        var citedLines = sources.Select(source => (source.Page, source.LineKey)).ToHashSet();
        var citedIds = sources.Select(source => (source.Page, source.BlockId)).ToHashSet();
        var matching = Lines(index.Blocks.Where(block => citedLines.Contains((block.Page, block.LineKey))))
            .Select(line => ReadPair(line, item)).OfType<Measurement>()
            .Where(candidate => SameValue(candidate.Value, value) && SameUnit(candidate.Unit, unit) &&
                candidate.Blocks.All(block => citedIds.Contains((block.Page, block.BlockId)))).Take(2).ToArray();
        return matching.Length == 1 ? matching[0] : null;
    }

    private static Measurement? ReadPair(Line line, string item)
    {
        var key = Label(item);
        var matches = new List<Measurement>();
        for (var i = 0; i < line.Blocks.Length; i++)
        {
            var label = line.Blocks[i];
            var colon = label.Text.IndexOfAny([':', '：']);
            var left = colon >= 0 ? label.Text[..colon] : label.Text;
            var inline = colon >= 0 ? label.Text[(colon + 1)..].Trim() : string.Empty;
            if (colon < 0 && label.Text.Length > item.Length && char.IsWhiteSpace(label.Text[item.Length]) &&
                label.Text.StartsWith(item, StringComparison.OrdinalIgnoreCase))
            {
                left = item;
                inline = label.Text[item.Length..].Trim();
            }
            if (Label(left) != key) continue;
            if (inline.Length > 0 && ValueAndUnit.Match(inline) is { Success: true } inside)
            {
                matches.Add(new(item, inside.Groups["value"].Value, inside.Groups["unit"].Value, label, [label]));
                continue;
            }
            if (inline.Length != 0 || i + 1 >= line.Blocks.Length) continue;
            var valueBlock = line.Blocks[i + 1];
            if (!IsAdjacent(label, valueBlock)) continue;
            if (ValueAndUnit.Match(valueBlock.Text) is { Success: true } cell)
                matches.Add(new(item, cell.Groups["value"].Value, cell.Groups["unit"].Value, valueBlock, [label, valueBlock]));
            else if (i + 2 < line.Blocks.Length && Number.IsMatch(valueBlock.Text) &&
                line.Blocks[i + 2] is { } unitBlock && IsAdjacent(valueBlock, unitBlock) && Unit.IsMatch(CleanUnit(unitBlock.Text)))
                matches.Add(new(item, valueBlock.Text, CleanUnit(unitBlock.Text), valueBlock, [label, valueBlock, unitBlock]));
        }
        return matches.Count == 1 ? matches[0] : null;
    }

    private static bool IsAdjacent(ReviewOcrSourceDto left, ReviewOcrSourceDto right) =>
        right.Bbox[0] >= left.Bbox[2] && right.Bbox[0] - left.Bbox[2] <= 8 * (left.Bbox[3] - left.Bbox[1]);

    private static Line[] Lines(IEnumerable<ReviewOcrSourceDto> blocks) => blocks.GroupBy(block => (block.Page, block.LineKey))
        .OrderBy(group => group.Key.Page).ThenBy(group => group.Min(block => block.Bbox[1]))
        .Select(group => new Line(group.OrderBy(block => block.Bbox[0]).ToArray())).ToArray();

    private sealed record Column(ReviewOcrSourceDto Header, double Left, double Right);

    private static Dictionary<string, Column>? Columns(Line header, params string[] wanted)
    {
        if (header.Blocks.Length < 2 || wanted.Any(name => header.Blocks.Count(block => Label(block.Text) == name) != 1))
            return null;
        var result = new Dictionary<string, Column>(StringComparer.Ordinal);
        for (var i = 0; i < header.Blocks.Length; i++)
        {
            var block = header.Blocks[i];
            var name = Label(block.Text);
            if (!wanted.Contains(name)) continue;
            var center = Center(block);
            var left = i > 0 ? (center + Center(header.Blocks[i - 1])) / 2 : block.Bbox[0] - (block.Bbox[2] - block.Bbox[0]);
            var right = i + 1 < header.Blocks.Length ? (center + Center(header.Blocks[i + 1])) / 2 :
                center + (center - left);
            if (left >= center || center >= right) return null;
            result.Add(name, new(block, left, right));
        }
        return result;
    }

    private static double Center(ReviewOcrSourceDto block) => (block.Bbox[0] + block.Bbox[2]) / 2d;

    private static ReviewOcrSourceDto? Cell(Line line, Column column, Regex? requiredText = null)
    {
        var matches = line.Blocks.Where(block => Center(block) >= column.Left && Center(block) < column.Right &&
            (requiredText is null || requiredText.IsMatch(block.Text))).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static ReviewOcrSourceDto? NumericCell(Line line, Column column) =>
        Cell(line, column, Scalar) is { } block &&
        decimal.TryParse(block.Text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _) ? block : null;

    private static decimal ReadNumber(string value) => decimal.Parse(value, CultureInfo.InvariantCulture);

    internal static string Label(string text) => text.Trim().TrimEnd(':', '：').TrimEnd().ToUpperInvariant() switch
    {
        "SPO₂" or "OXYGEN SATURATION" => "SPO2",
        "HEART RATE" => "HR",
        "BLOOD PRESSURE" => "BP",
        "BODY SURFACE AREA" => "BSA",
        var label => label
    };

    private static string CleanUnit(string unit) => unit.Trim().Trim('(', ')', '（', '）').Trim();

    internal static bool SameUnit(string first, string second) => string.Equals(
        CleanUnit(first).Replace('²', '2'), CleanUnit(second).Replace('²', '2'), StringComparison.OrdinalIgnoreCase);

    internal static bool SameValue(string first, string second) => string.Equals(first.Trim(), second.Trim(), StringComparison.Ordinal) ||
        Scalar.IsMatch(first) && Scalar.IsMatch(second) &&
        decimal.TryParse(first, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var a) &&
        decimal.TryParse(second, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var b) && a == b;

    internal static bool ValidMeasurement(string item, string value, string unit) => ItemLabel.IsMatch(item) &&
        Label(item) is not ("AGE" or "年齡" or "歲數" or "VITAL SIGNS" or "REPORT TYPE" or "CARDIAC_REPORT") &&
        Number.IsMatch(value) && (unit.Length == 0 || unit.Length <= 40 && Unit.IsMatch(CleanUnit(unit)));

    internal static bool IsFindingNoise(string text)
    {
        var line = text.Trim().TrimEnd('.','。');
        if (Label(line) is "VITAL SIGNS" or "VITALS" or "生命徵象" or "PRESSURE SUMMARY" or "PRESSURE SUMMARY (MMHG)" or "CARDIAC_REPORT" || EmptyValue.IsMatch(line))
            return true;
        var colon = line.IndexOfAny([':', '：', '=']);
        return colon > 0 && ItemLabel.IsMatch(line[..colon].Trim()) &&
            (string.IsNullOrWhiteSpace(line[(colon + 1)..]) || EmptyValue.IsMatch(line[(colon + 1)..].Trim()));
    }

    internal static bool IsAggregate(string text) => Aggregate.IsMatch(text) ||
        MeasurementContext.IsMatch(text) && (NumericRange.IsMatch(text) || MultiMeasurement.IsMatch(text));

    internal static bool DescribesMeasurement(string text, string item, string value)
    {
        var name = Label(item) switch
        {
            "HR" => "HR|heart rate|心率|心跳",
            "BP" => "BP|blood pressure|血壓",
            "SPO2" => "SpO2|SpO₂|oxygen saturation|血氧",
            _ => Regex.Escape(item)
        };
        return Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}])(?:{name})(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) &&
            Regex.IsMatch(text, $@"(?<![\d./]){Regex.Escape(value)}(?![\d./])", RegexOptions.CultureInvariant);
    }
}
