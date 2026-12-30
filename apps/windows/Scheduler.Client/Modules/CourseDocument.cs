using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.VisualBasic.FileIO;

namespace Scheduler.Client.Modules;

/// <summary>Data only. Never opens Excel, evaluates a formula, follows a relationship URL or executes HTML.</summary>
public sealed class CourseDocument
{
    private const int MaxColumns = 64;
    private const int MaxRows = 300;
    private const int MaxBytes = 4 * 1024 * 1024;
    private const int MaxCharacters = 1024 * 1024;
    private const int MaxSisBytes = 8 * 1024 * 1024;
    private readonly List<string[]> _rows = [];
    private int _characterCount;
    public string Text { get; private set; } = "";
    public IReadOnlyList<string[]> Rows => _rows;
    internal bool IsWorkbook { get; private set; }
    internal bool Uses1904Dates { get; private set; }

    private CourseDocument() { }

    public static CourseDocument Online() => new();

    public static async Task<CourseDocument> ReadFileAsync(string path, string format, CancellationToken ct = default)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (!Extensions(format).Contains(extension)) throw new PluginException("Format");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length <= 0 || stream.Length > (format == "hkust" ? MaxSisBytes : MaxBytes)) throw new PluginException("Size");
        var data = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            try
            {
                if (extension == ".xlsx") return ReadWorkbook(data);
                using var reader = new StreamReader(new MemoryStream(data), new UTF8Encoding(false, true), true);
                return FromText(reader.ReadToEnd(), format);
            }
            catch (Exception e) when (e is XmlException or InvalidDataException or DecoderFallbackException
                or IOException or FormatException or OverflowException or NotSupportedException)
            { throw new PluginException("Format", e); }
        }, ct).ConfigureAwait(false);
    }

    public static string[] Extensions(string format) => format switch
    {
        "table" => [".csv", ".tsv", ".xlsx", ".txt"],
        "html" or "hkust" => [".html", ".htm"],
        "text" => [".txt", ".csv", ".tsv", ".json"],
        _ => [],
    };

    public static CourseDocument FromText(string source, string format)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > (format == "hkust" ? MaxSisBytes : MaxCharacters) || source.Contains('\0'))
            throw new PluginException("Size");
        var sheet = new CourseDocument { Text = source.TrimStart('\uFEFF') };
        if (format != "table") return sheet;
        using var text = new StringReader(sheet.Text);
        string header = sheet.Text.TrimStart('\r', '\n', ' ').Split(['\n', '\r'], 2)[0];
        using var csv = new TextFieldParser(text) { HasFieldsEnclosedInQuotes = true, TrimWhiteSpace = true };
        csv.SetDelimiters(header.Contains('\t') ? "\t" : header.Contains(',') ? "," : ";");
        try
        {
            while (!csv.EndOfData)
                if (csv.ReadFields() is { } fields) sheet.AddRow(fields);
        }
        catch (MalformedLineException ex) { throw new PluginException("Format", ex); }
        return sheet;
    }

    private void AddRow(string[] fields)
    {
        if (fields.Length > MaxColumns || fields.Any(s => s.Length > 4096)) throw new PluginException("Size");
        if (fields.All(string.IsNullOrWhiteSpace)) return;
        _characterCount += fields.Sum(f => f.Length);
        if (_rows.Count >= MaxRows || _characterCount > MaxCharacters) throw new PluginException("Size");
        _rows.Add(fields);
    }

    private static CourseDocument ReadWorkbook(byte[] data)
    {
        using var archive = new ZipArchive(new MemoryStream(data, false), ZipArchiveMode.Read);
        if (archive.Entries.Count > 512) throw new PluginException("Size");
        var workbook = ReadXml(archive, "xl/workbook.xml");
        var first = workbook.Descendants().FirstOrDefault(e => e.Name.LocalName == "sheet");
        var id = first?.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value;
        if (string.IsNullOrEmpty(id)) throw new PluginException("Format");
        var rels = ReadXml(archive, "xl/_rels/workbook.xml.rels");
        var rel = rels.Descendants().FirstOrDefault(e => e.Name.LocalName == "Relationship" &&
            (string?)e.Attribute("Id") == id);
        var target = (string?)rel?.Attribute("Target");
        if (string.IsNullOrEmpty(target) || (string?)rel?.Attribute("TargetMode") == "External")
            throw new PluginException("Format");
        var path = target.StartsWith('/') ? target[1..] : "xl/" + target;
        if (!path.StartsWith("xl/worksheets/", StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal)
            || !path.EndsWith(".xml", StringComparison.Ordinal)) throw new PluginException("Format");
        string[] shared = archive.GetEntry("xl/sharedStrings.xml") == null ? [] :
            ReadXml(archive, "xl/sharedStrings.xml").Descendants().Where(e => e.Name.LocalName == "si")
                .Select(CellText).ToArray();
        var epoch = (string?)workbook.Descendants().FirstOrDefault(e => e.Name.LocalName == "workbookPr")?.Attribute("date1904");
        var sheet = new CourseDocument
        {
            IsWorkbook = true,
            Uses1904Dates = epoch switch
            {
                null or "0" or "false" => false,
                "1" or "true" => true,
                _ => throw new PluginException("Format")
            }
        };
        foreach (var row in ReadXml(archive, path).Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var values = new List<string>();
            foreach (var cell in row.Elements().Where(e => e.Name.LocalName == "c"))
            {
                var address = (string?)cell.Attribute("r");
                int column = address is null ? values.Count : Column(address);
                if (column < values.Count || column >= MaxColumns) throw new PluginException("Columns");
                while (values.Count < column) values.Add("");
                var raw = cell.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? "";
                var value = (string?)cell.Attribute("t") switch
                {
                    "inlineStr" => CellText(cell),
                    "s" => int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var i)
                        && i >= 0 && i < shared.Length ? shared[i] : throw new PluginException("Format"),
                    "e" => throw new PluginException("Format"),
                    _ => raw,
                };
                values.Add(value.Trim());
            }
            sheet.AddRow(values.ToArray());
        }
        return sheet;
    }

    private static int Column(string address)
    {
        var number = 0;
        foreach (char c in address.TakeWhile(char.IsAsciiLetter))
        {
            number = number * 26 + char.ToUpperInvariant(c) - 'A' + 1;
            if (number > MaxColumns) throw new PluginException("Columns");
        }
        return number - 1;
    }

    private static string CellText(XElement element) => string.Concat(
        element.Descendants().Where(e => e.Name.LocalName == "t" &&
            e.Parent?.Name.LocalName != "rPh").Select(e => e.Value));

    private static XDocument ReadXml(ZipArchive archive, string path)
    {
        var entry = archive.GetEntry(path) ?? throw new PluginException("Format");
        if (entry.Length > 6 * 1024 * 1024 || entry.IsEncrypted) throw new PluginException("Size");
        using var input = entry.Open();
        using var reader = XmlReader.Create(input, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 6 * 1024 * 1024,
            IgnoreComments = true, IgnoreProcessingInstructions = true,
        });
        return XDocument.Load(reader, LoadOptions.None);
    }
}
