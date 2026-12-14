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
        ReviewOcrSourceDto Dias, ReviewOcrSourceDto Hr, ReviewOcrSourceDto? Site, ReviewOcrSourceDto? Mean,
        ReviewOcrSourceDto Title, ReviewOcrSourceDto SysHeader, ReviewOcrSourceDto DiasHeader);

    private sealed record Line(ReviewOcrSourceDto[] Blocks);
    private sealed record PressureCell(string Kind, ReviewOcrSourceDto Title, ReviewOcrSourceDto Header,
        ReviewOcrSourceDto Time, ReviewOcrSourceDto Value, ReviewOcrSourceDto? Unit = null);
    private sealed record PressureInterval(string Kind, decimal Low, decimal High);
    private readonly List<PressureCell> pressureCells = [];
    private readonly List<(ReviewOcrSourceDto Table, ReviewOcrSourceDto Time)> measurementRows = [];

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
    private static readonly Regex WholeTableScope = new(
        @"^(?:across all (?:recorded )?(?:sites|time points)(?: and (?:sites|time points))?|全表|各部位|各時間點)\s*:\s*",
        MatchOptions);
    private static readonly Regex PressureRange = new(
        @"^(?:Pressure Summary(?:\s*\(mmHg\))?(?:\s*:\s*|\s+))?(?<column>systolic(?:\s+(?:BP|(?:blood )?pressure))?|sys|收縮壓|diastolic(?:\s+(?:BP|(?:blood )?pressure))?|dias|舒張壓|heart rate|HR|心率|心跳)(?:\s*(?:range|範圍))?\s*:?\s*(?<low>\d+(?:\.\d+)?)\s*(?:[~–—-]|至|\bto\b)\s*(?<high>\d+(?:\.\d+)?)\s*(?<unit>mmHg|BPM)$",
        MatchOptions);
    private static readonly Regex ManualRange = new(
        $@"^(?<name>[\p{{L}}\p{{N}} ]+?)(?:\s+(?:(?:ranges?|ranged|ranging|was|were|is|are)\s+)?(?:from|between)\s+|\s+(?:ranges?|ranged)\s*:?\s*|\s*(?:範圍|介於|為)\s*:?\s*|\s*:\s*|\s+)(?<low>{NumberPattern})\s*(?:[~–—−-]|至|\bto\b|\band\b)\s*(?<high>{NumberPattern})\s*(?<unit>mmHg|BPM|%)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex MultiMeasurement = new(@"\b(?:(?:BP|HR|SpO2)\s*[:=]?\s*)?\d+(?:/\d+){0,2}(?:\s*(?:mmHg|BPM|%))?\s*(?:,|、|;|及|和|\band\b)\s*\d+(?:/\d+){0,2}", MatchOptions);

    public List<Measurement> Local { get; } = [];
    public List<PressureRow> PressureRows { get; } = [];
    public bool HasCardiacLayout { get; private set; }
    public bool PressureRowsComplete { get; private set; } = true;

    // Read existing OCR table columns for manual evidence only. This creates no Observation.
    internal IReadOnlyList<ReviewOcrSourceDto> FindSupplyEvidence(string claim, IReadOnlyList<ReviewOcrSourceDto> cited)
        => ReadSupplyEvidence(cited.Select(source => source.Page).ToHashSet(),
            (item, size, manufacturer) => cited.Contains(size) && cited.Contains(manufacturer) &&
                NormalizeSupply(claim) == NormalizeSupply($"{item.Text} {size.Text}, {manufacturer.Text}"))
            is [var unique] ? unique : [];

    internal IReadOnlyList<ReviewOcrSourceDto> FindReportOverviewEvidence(string claim)
    {
        var text = claim.Normalize(System.Text.NormalizationForm.FormKC).Trim().TrimEnd('.', '。');
        var deviceList = Regex.Match(text,
            @"^(?:(?:the report|the (?:supplies|equipment) (?:summary|table)) (?:documents|lists|records) |(?:documented|listed) (?:supplies|devices|equipment) include |(?:報告|器材表|耗材表)(?:記載|列出))(?<items>.+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (deviceList.Success)
        {
            var rows = new List<ReviewOcrSourceDto>();
            foreach (var entry in Regex.Split(deviceList.Groups["items"].Value, @"\s*(?:,|、|，|\band\b|及|與)\s*",
                RegexOptions.IgnoreCase).Where(entry => entry.Length > 0))
            {
                var name = Regex.Replace(entry.Trim(), @"^(?:a|an|the)\s+", "", RegexOptions.IgnoreCase);
                var matches = ReadSupplyEvidence(index.Blocks.Select(block => block.Page).ToHashSet(),
                    (item, _, _) => string.Equals(item.Text.Trim(), name, StringComparison.OrdinalIgnoreCase) ||
                        Regex.IsMatch(name, @"^[a-z]+s?$", RegexOptions.IgnoreCase) &&
                        Regex.IsMatch(item.Text, $@"\b{Regex.Escape(name.TrimEnd('s', 'S'))}s?\b", RegexOptions.IgnoreCase));
                if (matches.Count == 0) return [];
                rows.AddRange(matches.SelectMany(row => row));
            }
            return rows.Distinct().ToArray();
        }

        // A report heading supports the examination type, without implying a completed intervention.
        var heading = Regex.Replace(text, @"^(?:the report (?:describes|documents|records) (?:an? )?|本報告(?:記載|為))",
            "", RegexOptions.IgnoreCase);
        if (heading == text) return [];
        var title = Regex.Replace(heading, @"\s+(?:examination|study|report)$|(?:檢查報告|報告)$",
            "", RegexOptions.IgnoreCase);
        return index.Blocks.Where(block => Regex.IsMatch(block.Text, @"(?:\breport|\bexamination|檢查報告)\s*$",
                RegexOptions.IgnoreCase) && string.Equals(title, Regex.Replace(block.Text.Trim(),
                @"\s+(?:examination|study|report)$|(?:檢查報告|報告)$", "", RegexOptions.IgnoreCase),
                StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() is [var single] ? [single] : [];
    }

    private List<ReviewOcrSourceDto[]> ReadSupplyEvidence(HashSet<int> pages,
        Func<ReviewOcrSourceDto, ReviewOcrSourceDto, ReviewOcrSourceDto, bool> supports)
    {
        var matches = new List<ReviewOcrSourceDto[]>();
        foreach (var page in index.Blocks.Where(block => pages.Contains(block.Page))
            .GroupBy(block => block.Page))
        {
            foreach (var title in page.Where(block => Label(block.Text) == "SUPPLIES SUMMARY"))
            {
                var lines = TableLines(page.Where(block => CenterY(block) > CenterY(title)));
                if (lines.Length == 0 || Columns(lines[0], "TIME", "SIZE", "MANUFACTURER", "ITEM NAME") is not { } columns)
                    continue;
                foreach (var line in lines.Skip(1))
                {
                    if (line.Blocks.Length == 1 && Label(line.Blocks[0].Text) == "(MODEL)") continue;
                    if (Cell(line, columns["TIME"]) is not { } time || !Time.IsMatch(time.Text)) break;
                    var size = Cell(line, columns["SIZE"]);
                    var manufacturer = Cell(line, columns["MANUFACTURER"]);
                    var item = Cell(line, columns["ITEM NAME"]);
                    if (size is null || manufacturer is null || item is null || !supports(item, size, manufacturer)) continue;
                    matches.Add([title, columns["SIZE"].Header, columns["MANUFACTURER"].Header,
                        columns["ITEM NAME"].Header, time, size, manufacturer, item]);
                }
            }
        }
        return matches;
    }

    private static string NormalizeSupply(string value) =>
        Regex.Replace(value.Normalize(System.Text.NormalizationForm.FormKC).Trim().TrimEnd('.', '。'),
            @"\s+", " ").ToUpperInvariant();

    public void ReadLocal()
    {
        foreach (var page in index.Blocks.GroupBy(block => block.Page).OrderBy(page => page.Key))
        {
            // Use geometry only inside named tables. Keep the original OCR line keys for
            // evidence, existing draft bindings, and non-table measurements.
            var titles = page.Where(block => Label(block.Text) is "VITAL SIGNS" or "PRESSURE SUMMARY (MMHG)" or "PRESSURE SUMMARY")
                .OrderBy(CenterY).ToArray();
            for (var i = 0; i < titles.Length; i++)
            {
                var title = titles[i];
                var end = i + 1 < titles.Length ? CenterY(titles[i + 1]) : double.PositiveInfinity;
                var lines = TableLines(page.Where(block => CenterY(block) > CenterY(title) && CenterY(block) < end));
                if (Label(title.Text) == "VITAL SIGNS")
                    ReadVitalRows(lines, title, page);
                else
                    ReadPressureRows(lines, title);
            }
        }
    }

    private void ReadVitalRows(Line[] lines, ReviewOcrSourceDto title, IEnumerable<ReviewOcrSourceDto> page)
    {
        if (lines.Length == 0 || Columns(lines[0], "TIME", "SPO2", "HR", "BP") is not { } columns) return;
        if (!Local.Any(measurement => measurement.ValueBlock.Page == title.Page))
        {
            foreach (var line in Lines(page.Where(block => CenterY(block) < CenterY(title))))
            {
                foreach (var (name, unit) in new[] { ("Height", "cm"), ("Weight", "kg"), ("BSA", "m²") })
                    if (ReadPair(line, name) is { } measurement && SameUnit(unit, measurement.Unit)) Local.Add(measurement);
            }
        }
        HasCardiacLayout = true;

        if (lines.Length < 3 || Cell(lines[1], columns["TIME"]) is { } firstTime && Time.IsMatch(firstTime.Text)) return;
        var units = lines[1];
        var firstReading = IsRespiratoryUnitContinuation(lines[0], units, lines[2]) ? 3 : 2;
        foreach (var line in lines.Skip(firstReading))
        {
            if (Cell(line, columns["TIME"]) is not { } time || !Time.IsMatch(time.Text)) break;
            measurementRows.Add((title, time));
            foreach (var (name, unit) in new[] { ("SpO2", "%"), ("HR", "BPM"), ("BP", "mmHg") })
            {
                var column = columns[Label(name)];
                var unitBlock = Cell(units, column);
                var value = Cell(line, column);
                if (unitBlock is null || !SameUnit(unitBlock.Text, unit) || value is null ||
                    !(name == "BP" ? Number : Scalar).IsMatch(value.Text)) continue;
                Local.Add(new(name, value.Text, CleanUnit(unitBlock.Text), value, [column.Header, unitBlock, time, value]));
                pressureCells.Add(new(Label(name), title, column.Header, time, value, unitBlock));
            }
        }
    }

    private static bool IsRespiratoryUnitContinuation(Line header, Line units, Line next)
    {
        if (next.Blocks is not [var suffix] ||
            Columns(header, "RR") is not { } columns ||
            Cell(units, columns["RR"]) is not { } prefix ||
            Cell(next, columns["RR"]) != suffix ||
            !string.Equals(prefix.Text.Trim(), "(per", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(suffix.Text.Trim(), "min)", StringComparison.OrdinalIgnoreCase)) return false;

        var overlap = Math.Min(prefix.Bbox[2], suffix.Bbox[2]) - Math.Max(prefix.Bbox[0], suffix.Bbox[0]);
        var width = Math.Min(prefix.Bbox[2] - prefix.Bbox[0], suffix.Bbox[2] - suffix.Bbox[0]);
        var height = Math.Min(prefix.Bbox[3] - prefix.Bbox[1], suffix.Bbox[3] - suffix.Bbox[1]);
        return overlap >= width * 0.5 && CenterY(suffix) > CenterY(prefix) &&
            suffix.Bbox[1] - prefix.Bbox[3] <= height * 0.5;
    }

    private void ReadPressureRows(Line[] lines, ReviewOcrSourceDto title)
    {
        if (lines.Length == 0 || Columns(lines[0], "TIME", "SITE", "SYS", "DIAS", "HR") is not { } columns)
        {
            PressureRowsComplete = false;
            return;
        }

        var mean = Columns(lines[0], "MEAN")?.GetValueOrDefault("MEAN");
        var first = PressureRows.Count;
        foreach (var line in lines.Skip(1))
        {
            var time = Cell(line, columns["TIME"]);
            var sys = NumericCell(line, columns["SYS"]);
            var dias = NumericCell(line, columns["DIAS"]);
            var hr = NumericCell(line, columns["HR"]);
            if (time is null || !Time.IsMatch(time.Text))
            {
                // A second line of header units is allowed before the first reading.
                if (sys is not null || dias is not null || hr is not null) PressureRowsComplete = false;
                if (PressureRows.Count > first || !line.Blocks.All(block =>
                    Label(block.Text) is "WAVE" or "DP/DT" || SameUnit(block.Text, "BPM") || SameUnit(block.Text, "mmHg"))) break;
                continue;
            }

            var site = Cell(line, columns["SITE"]);
            measurementRows.Add((title, time));
            AddPressureCell("SYS", sys);
            AddPressureCell("DIAS", dias);
            AddPressureCell("HR", hr);
            if (mean is not null && NumericCell(line, mean) is { } meanValue)
                pressureCells.Add(new("MEAN", title, mean.Header, time, meanValue));

            void AddPressureCell(string kind, ReviewOcrSourceDto? value)
            {
                if (value is not null)
                    pressureCells.Add(new(kind, title, columns[kind].Header, time, value));
            }

            if (site is null || sys is null || dias is null || hr is null) PressureRowsComplete = false;
            if (sys is null || dias is null || hr is null) continue;
            PressureRows.Add(new(time, sys, dias, hr, site, mean is null ? null : NumericCell(line, mean),
                title, columns["SYS"].Header, columns["DIAS"].Header));
        }
        if (PressureRows.Count == first) PressureRowsComplete = false;
    }

    private static double CenterY(ReviewOcrSourceDto block) => (block.Bbox[1] + block.Bbox[3]) / 2d;

    private static Line[] TableLines(IEnumerable<ReviewOcrSourceDto> blocks)
    {
        var rows = new List<List<ReviewOcrSourceDto>>();
        foreach (var block in blocks.OrderBy(CenterY).ThenBy(block => block.Bbox[0]))
        {
            var row = rows.LastOrDefault();
            if (row is null || !SameTableLine(row[0], block))
            {
                row = [];
                rows.Add(row);
            }
            row.Add(block);
        }
        return rows.Select(row => new Line(row.OrderBy(block => block.Bbox[0]).ToArray())).ToArray();
    }

    private static bool SameTableLine(ReviewOcrSourceDto anchor, ReviewOcrSourceDto block)
    {
        var height = Math.Min(anchor.Bbox[3] - anchor.Bbox[1], block.Bbox[3] - block.Bbox[1]);
        var overlap = Math.Min(anchor.Bbox[3], block.Bbox[3]) - Math.Max(anchor.Bbox[1], block.Bbox[1]);
        return overlap >= height * 0.5 && Math.Abs(CenterY(anchor) - CenterY(block)) <= height * 0.5;
    }

    public (string Note, ReviewOcrSourceDto[] Blocks) CompareAggregate(string claim, IReadOnlyList<ReviewOcrSourceDto> citations)
    {
        const string insufficient = "來源證據不足，請人工核對完整表格";
        var bloodPressure = PressureContext.IsMatch(claim);
        var heartRate = HeartRateContext.IsMatch(claim);
        if (PressureRows.Count == 0 || (!bloodPressure && !heartRate)) return (insufficient, []);

        var values = PressureRows.SelectMany(row => new[] { row.Sys, row.Dias, row.Hr }).ToArray();
        var comparisonBlocks = values.Concat(PressureRows.Select(row => row.Time)).ToArray();
        if (PressureRows.Select(row => (row.Title.Page, row.Title.BlockId)).Distinct().Skip(1).Any())
            return ($"{insufficient}。報告有多個壓力表格，須先核對各表適用範圍。", comparisonBlocks);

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

    internal bool HasCompletePressureEvidence(IReadOnlyList<ReviewOcrSourceDto> comparison)
    {
        if (!PressureRowsComplete || PressureRows.Count == 0 ||
            PressureRows.Select(row => (row.Title.Page, row.Title.BlockId)).Distinct().Skip(1).Any()) return false;

        var blocks = comparison.Select(block => (block.Page, block.BlockId)).ToHashSet();
        return PressureRows.SelectMany(row => new[] { row.Time, row.Sys, row.Dias, row.Hr })
            .All(block => blocks.Contains((block.Page, block.BlockId)));
    }

    internal bool SupportsPressureRanges(string claim, IReadOnlyList<ReviewOcrSourceDto> comparison)
    {
        if (!HasCompletePressureEvidence(comparison)) return false;
        return ReadPressureIntervals(claim) is { } intervals && intervals.All(interval =>
        {
            var values = PressureRows.Select(row => ReadNumber(interval.Kind switch
            {
                "SYS" => row.Sys.Text,
                "DIAS" => row.Dias.Text,
                _ => row.Hr.Text
            }));
            return values.Min() == interval.Low && values.Max() == interval.High;
        });
    }

    internal IReadOnlyList<ReviewOcrSourceDto> FindManualPressureRangeEvidence(string claim,
        IReadOnlyList<int> pages, IReadOnlyList<ReviewOcrSourceDto> cited, out bool fullyCited, out bool conflict)
    {
        fullyCited = false;
        conflict = false;
        var normalized = claim.Normalize(System.Text.NormalizationForm.FormKC).Trim().TrimEnd('。', '.');
        var intervals = normalized.Split([',', ';', '、', '\n']).Select(clause =>
        {
            var text = Regex.Replace(clause.Trim(), @"^the (?:pressure summary|measurement table) (?:shows|records|indicates)\s+",
                "", RegexOptions.IgnoreCase);
            var scoped = Regex.Replace(WholeTableScope.Replace(text, "", 1),
                @"\s+across (?:all|different|multiple) (?:recorded |anatomical )?(?:sites|time points)$", "",
                RegexOptions.IgnoreCase);
            var match = ManualRange.Match(scoped);
            return (Match: match, Kind: ManualRangeKind(match.Groups["name"].Value));
        }).ToArray();
        if (intervals.Any(interval => !interval.Match.Success)) return [];
        var tables = pressureCells.GroupBy(cell => cell.Title).ToArray();
        var referencedTables = tables.Where(table => cited.Contains(table.Key) ||
            table.Any(cell => cited.Contains(cell.Header) || cited.Contains(cell.Value) || cited.Contains(cell.Time))).ToArray();
        var candidates = referencedTables.Length == 0 ? tables : referencedTables;
        var matchingPages = candidates.Where(table => pages.Contains(table.Key.Page) &&
            intervals.All(interval => table.Any(cell => cell.Kind == interval.Kind))).Take(2).ToArray();
        if (matchingPages is not [var table]) return [];
        var evidence = new List<ReviewOcrSourceDto> { table.Key };
        var times = measurementRows.Where(row => row.Table == table.Key).Select(row => row.Time).Distinct().ToArray();
        var covered = true;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (interval, kind) in intervals)
        {
            if (!seen.Add(kind)) return [];
            var unit = kind switch { "HR" => "BPM", "SPO2" => "%", _ => "mmHg" };
            if (!SameUnit(interval.Groups["unit"].Value, unit))
            {
                conflict = true;
                return [];
            }
            var cells = table.Where(cell => cell.Kind == kind && (cell.Unit is not null
                ? SameUnit(cell.Unit.Text, unit) : table.Key.Text.Trim().EndsWith("(mmHg)", StringComparison.OrdinalIgnoreCase))).ToArray();
            if (cells.Length == 0) return [];
            var low = ReadComponents(interval.Groups["low"].Value);
            var high = ReadComponents(interval.Groups["high"].Value);
            var values = cells.Select(cell => ReadComponents(cell.Value.Text)).ToArray();
            // Partial OCR can support a manual review only when both reported extrema are
            // visible in the same column and none of its readable values contradicts them.
            if (low.Length == 0 || low.Length != high.Length || values.Any(value => value.Length != low.Length)) return [];
            conflict = Enumerable.Range(0, low.Length).Any(column =>
                values.Min(value => value[column]) < low[column] || values.Max(value => value[column]) > high[column]);
            var unreadRows = times.Length - cells.Select(cell => cell.Time).Distinct().Count();
            var missingExtrema = (values.Any(value => value.SequenceEqual(low)) ? 0 : 1) +
                (low.SequenceEqual(high) || values.Any(value => value.SequenceEqual(high)) ? 0 : 1);
            // Only an unreadable cell in this same column can account for a missing endpoint.
            // The row anchor is evidence of the gap, not of the value the reviewer confirmed.
            if (unreadRows == 0 && missingExtrema > 0) conflict = true;
            if (conflict || missingExtrema > unreadRows) return [];
            evidence.AddRange(cells.SelectMany(cell => new[] { cell.Header, cell.Time, cell.Value }));
            evidence.AddRange(cells.Select(cell => cell.Unit).OfType<ReviewOcrSourceDto>());
            if (unreadRows > 0) evidence.AddRange(times);
            covered &= unreadRows == 0 && cells.All(cell => cited.Contains(cell.Value));
        }
        fullyCited = covered;
        return evidence.Distinct().ToArray();
    }

    private static string ManualRangeKind(string name) => Label(name) switch
    {
        "SYSTOLIC" or "SYSTOLIC PRESSURE" or "SYSTOLIC PRESSURES" or "SYSTOLIC BLOOD PRESSURE" or "SYSTOLIC BP" or "收縮壓" => "SYS",
        "DIASTOLIC" or "DIASTOLIC PRESSURE" or "DIASTOLIC PRESSURES" or "DIASTOLIC BLOOD PRESSURE" or "DIASTOLIC BP" or "舒張壓" => "DIAS",
        "MEAN ARTERIAL PRESSURE" or "MAP" or "平均動脈壓" or "平均壓" => "MEAN",
        "心率" or "心跳" => "HR",
        "血壓" => "BP",
        "血氧" or "血氧飽和度" => "SPO2",
        var label => label
    };

    private static decimal[] ReadComponents(string text)
    {
        var pieces = text.Split('/');
        var numbers = new decimal[pieces.Length];
        for (var i = 0; i < pieces.Length; i++)
            if (!decimal.TryParse(pieces[i], NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out numbers[i])) return [];
        return numbers;
    }

    internal static bool IsTableTime(string text) => Time.IsMatch(text);

    private static IReadOnlyList<PressureInterval>? ReadPressureIntervals(string claim)
    {
        var normalized = claim.Normalize(System.Text.NormalizationForm.FormKC).Trim().TrimEnd('。', '.');
        var intervals = new List<PressureInterval>();
        foreach (var clause in normalized.Split([',', ';', '、', '\n']))
        {
            var match = PressureRange.Match(WholeTableScope.Replace(clause.Trim(), "", 1));
            if (!match.Success) return null;
            var column = Label(match.Groups["column"].Value);
            var kind = column switch
            {
                "收縮壓" or "SYS" => "SYS",
                "舒張壓" or "DIAS" => "DIAS",
                "HR" or "HEART RATE" or "心率" or "心跳" => "HR",
                _ when column.StartsWith("SYSTOLIC", StringComparison.Ordinal) => "SYS",
                _ => "DIAS"
            };
            if (intervals.Any(interval => interval.Kind == kind) ||
                !SameUnit(match.Groups["unit"].Value, kind == "HR" ? "BPM" : "mmHg") ||
                !decimal.TryParse(match.Groups["low"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var low) ||
                !decimal.TryParse(match.Groups["high"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var high) ||
                low > high) return null;
            intervals.Add(new(kind, low, high));
        }
        return intervals;
    }

    public Measurement? ReadCitedMeasurement(string item, string value, string unit, IReadOnlyList<ReviewOcrSourceDto> sources)
    {
        var citedLines = sources.Select(source => (source.Page, source.LineKey)).Distinct().Take(2).ToArray();
        if (citedLines.Length != 1) return null;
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
