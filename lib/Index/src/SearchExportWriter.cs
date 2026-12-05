using System.Globalization;
using System.Text;

namespace Syno.Index;

public enum SearchExportFormat { Csv, Tsv, Txt }

public enum SearchExportColumn { Size, DateModified, DateCreated, Extension, Attributes, Files, Folders, Writes, Written }

/// <summary>Writes gozler-compatible UTF-8 search output to a caller-owned stream.</summary>
public sealed class SearchExportWriter : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly SearchExportFormat _format;
    private readonly SearchExportColumn[] _columns;
    private readonly char _separator;
    private readonly TimeZoneInfo _timeZone;

    public SearchExportWriter(Stream output, SearchExportFormat format, IReadOnlyList<SearchExportColumn> columns,
        TimeZoneInfo? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(columns);
        if (!Enum.IsDefined(format))
            throw new ArgumentOutOfRangeException(nameof(format));
        _format = format;
        _columns = format == SearchExportFormat.Txt ? [] : [.. columns];
        _separator = format == SearchExportFormat.Tsv ? '\t' : ',';
        _timeZone = timeZone ?? TimeZoneInfo.Local;
        Fields = _columns.Aggregate(SearchFields.None, (fields, column) => fields | Field(column));
        _writer = new StreamWriter(output, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), 32_768, leaveOpen: true)
        {
            NewLine = "\r\n"
        };
        try
        {
            if (format != SearchExportFormat.Txt)
            {
                foreach (var column in _columns)
                {
                    _writer.Write(Header(column));
                    _writer.Write(_separator);
                    if (column == SearchExportColumn.Written)
                    {
                        _writer.Write("Written At Least");
                        _writer.Write(_separator);
                    }
                }
                _writer.WriteLine("Filename");
            }
        }
        catch
        {
            _writer.Dispose();
            throw;
        }
    }

    public SearchFields Fields { get; }

    public void Write(SearchRow row)
    {
        if (row.Path is not { } path)
            return;
        foreach (var column in _columns)
        {
            switch (column)
            {
                case SearchExportColumn.Size: WriteNumber(row.Bytes); break;
                case SearchExportColumn.DateModified: WriteDate(row.Modified); break;
                case SearchExportColumn.DateCreated: WriteDate(row.Details?.Created); break;
                case SearchExportColumn.Extension:
                    var name = path.AsSpan((path.LastIndexOf('\\') + 1));
                    var dot = row.IsDirectory ? -1 : name.LastIndexOf('.');
                    WriteText(dot < 0 ? default : name[(dot + 1)..]);
                    break;
                case SearchExportColumn.Attributes:
                    WriteNumber(row.Attributes is { } attributes ? (uint)attributes : null);
                    break;
                case SearchExportColumn.Files: WriteNumber(row.Details?.Files); break;
                case SearchExportColumn.Folders: WriteNumber(row.Details?.Folders); break;
                case SearchExportColumn.Writes: WriteNumber(row.Details?.Writes?.Count); break;
                case SearchExportColumn.Written:
                    WriteNumber(row.Details?.Writes?.Bytes);
                    _writer.Write(_separator);
                    if (row.Details?.Writes is { BytesAtLeast: true })
                        _writer.Write('1');
                    break;
            }
            _writer.Write(_separator);
        }
        WriteText(path);
        _writer.WriteLine();
    }

    private void WriteText(ReadOnlySpan<char> text)
    {
        var quote = _format == SearchExportFormat.Csv || _format == SearchExportFormat.Tsv &&
            (text.Contains(_separator) || text.IndexOfAny('"', '\r', '\n') >= 0);
        if (!quote)
        {
            _writer.Write(text);
            return;
        }
        _writer.Write('"');
        for (int index; (index = text.IndexOf('"')) >= 0;)
        {
            _writer.Write(text[..(index + 1)]);
            _writer.Write('"');
            text = text[(index + 1)..];
        }
        _writer.Write(text);
        _writer.Write('"');
    }

    private void WriteNumber(ulong? value)
    {
        if (value is not ulong number)
            return;
        Span<char> text = stackalloc char[20];
        number.TryFormat(text, out var length, provider: CultureInfo.InvariantCulture);
        _writer.Write(text[..length]);
    }

    private void WriteDate(DateTimeOffset? value)
    {
        if (value is not { } date)
            return;
        Span<char> text = stackalloc char[19];
        var local = TimeZoneInfo.ConvertTime(date, _timeZone);
        local.TryFormat(text, out var length, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        _writer.Write(text[..length]);
    }

    private static string Header(SearchExportColumn column) => column switch
    {
        SearchExportColumn.DateModified => "Date Modified",
        SearchExportColumn.DateCreated => "Date Created",
        _ => column.ToString()
    };

    private static SearchFields Field(SearchExportColumn column) => column switch
    {
        SearchExportColumn.Size => SearchFields.Size,
        SearchExportColumn.DateModified => SearchFields.DateModified,
        SearchExportColumn.DateCreated => SearchFields.DateCreated,
        SearchExportColumn.Extension => SearchFields.None,
        SearchExportColumn.Attributes => SearchFields.Attributes,
        SearchExportColumn.Files or SearchExportColumn.Folders => SearchFields.Counts,
        SearchExportColumn.Writes or SearchExportColumn.Written => SearchFields.Writes,
        _ => throw new ArgumentOutOfRangeException(nameof(column))
    };

    public void Dispose() => _writer.Dispose();
}
