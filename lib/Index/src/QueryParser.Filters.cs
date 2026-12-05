using System.Globalization;

namespace Syno.Index;

internal sealed partial class QueryParser
{
    private static ulong? Natural(string value)
    {
        var text = value.Trim();
        return !text.StartsWith('-') &&
            ulong.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;
    }

    private static QueryRange Count(string value, int column) =>
        Range(value, Natural, "count", column);

    private static QueryRange Repeats(string value, int column) => value.Trim().Length == 0 ? new(2, ulong.MaxValue) :
        Natural(value) is ulong number ? new(number, ulong.MaxValue) : Count(value, column);

    private static QueryRange Size(string value, int column, ulong kilo = 1024)
    {
        const ulong mb = 1024 * 1024;
        return value.Trim().ToLowerInvariant() switch
        {
            "empty" => new(0, 0),
            "tiny" => new(1, 10 * 1024),
            "small" => new(10 * 1024 + 1, 100 * 1024),
            "medium" => new(100 * 1024 + 1, mb),
            "large" => new(mb + 1, 16 * mb),
            "huge" => new(16 * mb + 1, 128 * mb),
            "gigantic" => new(128 * mb + 1, ulong.MaxValue),
            _ => Range(value, text => Bytes(text, kilo), "size", column)
        };
    }

    private static ulong? Bytes(string value, ulong kilo)
    {
        var text = value.Trim().ToLowerInvariant();
        var unit = text.EndsWith('b') && text.Length > 1 ? text[^2] : '\0';
        var factor = unit switch
        {
            'k' => kilo,
            'm' => kilo * kilo,
            'g' => kilo * kilo * kilo,
            't' => kilo * kilo * kilo * kilo,
            _ => 1UL
        };
        var number = Natural(factor != 1 ? text[..^2] : text.EndsWith('b') ? text[..^1] : text);
        return number is ulong size && size <= ulong.MaxValue / factor ? size * factor : null;
    }

    private static QueryRange Range(string value, Func<string, ulong?> number, string description, int column)
    {
        ulong Read(string text) => number(text) ??
            throw new QuerySyntaxException($"Invalid {description} range '{value}'.", column);

        var text = value.Trim();
        var separator = text.IndexOf("..", StringComparison.Ordinal);
        if (separator >= 0)
        {
            var lo = text[..separator].Trim();
            var hi = text[(separator + 2)..].Trim();
            return new(lo.Length == 0 ? 0 : Read(lo), hi.Length == 0 ? ulong.MaxValue : Read(hi));
        }
        if (text.StartsWith(">=", StringComparison.Ordinal))
            return new(Read(text[2..]), ulong.MaxValue);
        if (text.StartsWith("<=", StringComparison.Ordinal))
            return new(0, Read(text[2..]));
        if (text.StartsWith('>'))
        {
            var min = Read(text[1..]);
            return min == ulong.MaxValue ? new(1, 0) : new(min + 1, ulong.MaxValue);
        }
        if (text.StartsWith('<'))
        {
            var max = Read(text[1..]);
            return max == 0 ? new(1, 0) : new(0, max - 1);
        }
        var exact = Read(text.StartsWith('=') ? text[1..] : text);
        return new(exact, exact);
    }

    private static FileAttributes ReadAttributes(string value, int column)
    {
        FileAttributes attributes = 0;
        foreach (var letter in value)
            attributes |= char.ToUpperInvariant(letter) switch
            {
                'R' => FileAttributes.ReadOnly,
                'H' => FileAttributes.Hidden,
                'S' => FileAttributes.System,
                'D' => FileAttributes.Directory,
                'A' => FileAttributes.Archive,
                'V' => FileAttributes.IntegrityStream,
                'X' => FileAttributes.NoScrubData,
                'N' => FileAttributes.Normal,
                'T' => FileAttributes.Temporary,
                'L' => FileAttributes.ReparsePoint,
                'C' => FileAttributes.Compressed,
                'O' => FileAttributes.Offline,
                'I' => FileAttributes.NotContentIndexed,
                'E' => FileAttributes.Encrypted,
                'U' => (FileAttributes)0x10_0000,
                'P' => (FileAttributes)0x8_0000,
                'M' => (FileAttributes)0x40_0000,
                _ => throw new QuerySyntaxException($"Unknown attribute '{letter}'.", column)
            };
        return attributes;
    }

    private static QueryField? DateField(string name) => name switch
    {
        "dm" or "datemodified" or "date-modified" => QueryField.DateModified,
        "dc" or "datecreated" or "date-created" => QueryField.DateCreated,
        "rc" or "recentchange" or "date-recently-changed" => QueryField.DateChanged,
        _ => null
    };

    private static (QueryField Field, EntryKind? Kind)? RelativeField(string name)
    {
        return name switch
        {
            "child-count" or "childcount" => (QueryField.ChildCount, null),
            "child-file-count" or "childfilecount" => (QueryField.ChildCount, EntryKind.File),
            "child-folder-count" or "childfoldercount" => (QueryField.ChildCount, EntryKind.Folder),
            "descendant-count" or "descendantcount" => (QueryField.DescendantCount, null),
            "descendant-file-count" or "descendantfilecount" => (QueryField.DescendantCount, EntryKind.File),
            "descendant-folder-count" or "descendantfoldercount" => (QueryField.DescendantCount, EntryKind.Folder),
            "sibling-count" or "siblingcount" => (QueryField.SiblingCount, null),
            "sibling-file-count" or "siblingfilecount" => (QueryField.SiblingCount, EntryKind.File),
            "sibling-folder-count" or "siblingfoldercount" => (QueryField.SiblingCount, EntryKind.Folder),
            "child-size" or "childsize" => (QueryField.ChildSize, null),
            "child-file-size" or "childfilesize" => (QueryField.ChildSize, EntryKind.File),
            "child-folder-size" or "childfoldersize" => (QueryField.ChildSize, EntryKind.Folder),
            "childdm" or "child-date-modified" or "childdatemodified" => (QueryField.ChildDateModified, null),
            "childfiledm" or "child-file-date-modified" or "childfiledatemodified" => (QueryField.ChildDateModified, EntryKind.File),
            "childfolderdm" or "child-folder-date-modified" or "childfolderdatemodified" => (QueryField.ChildDateModified, EntryKind.Folder),
            _ => null
        };
    }

    private Operand ReadRelative(QueryField field, EntryKind? kind, string value, int column, ulong kilo)
    {
        if (field == QueryField.ChildDateModified)
            return One(new QueryTest.Dates(field, ReadDateRange(value, column), kind));
        var range = field == QueryField.ChildSize ? Size(value, column, kilo)
            : value.Trim().Length == 0 && (field is QueryField.DescendantCount or QueryField.SiblingCount)
                ? new(1, ulong.MaxValue) : Count(value, column);
        return One(new QueryTest.RelativeRange(field, kind, range));
    }

    private static (QueryRelation Relation, EntryKind? Kind)? Related(string name)
    {
        var compact = name.Replace("-", "");
        var kind = compact.EndsWith("file", StringComparison.Ordinal) ? EntryKind.File
            : compact.EndsWith("folder", StringComparison.Ordinal) ? EntryKind.Folder : (EntryKind?)null;
        if (kind is not null)
            compact = compact[..^(kind == EntryKind.File ? 4 : 6)];
        if (name is "child-name" or "sibling-name")
            return (QueryRelation.ParentChild, null);
        (QueryRelation Relation, string Spelling)? family = compact switch
        {
            "descendant" => (QueryRelation.Descendant, "descendant"),
            "sibling" => (QueryRelation.Sibling, "sibling"),
            "parentchild" => (QueryRelation.ParentChild, "parent-child"),
            "parentsibling" => (QueryRelation.ParentSibling, "parent-sibling"),
            "ancestorchild" => (QueryRelation.AncestorChild, "ancestor-child"),
            "ancestorsibling" => (QueryRelation.AncestorSibling, "ancestor-sibling"),
            _ => null
        };
        if (family is not { } match)
            return null;
        var suffix = kind == EntryKind.File ? "file" : kind == EntryKind.Folder ? "folder" : "";
        var spelled = suffix.Length == 0 ? match.Spelling : match.Spelling + "-" + suffix;
        return name == spelled || name == compact + suffix ? (match.Relation, kind) : null;
    }

    private static string? TypeExtensions(string name) => name switch
    {
        "audio" => "aac;ac3;adt;adts;aif;aifc;aiff;amr;ape;au;cda;dts;ec3;fla;flac;lpcm;m1a;m2a;" +
            "m3u;m3u8;m4a;m4b;m4p;mid;midi;mka;mp2;mp3;mpa;mpc;oga;ogg;opus;ra;rmi;snd;wav;wax;weba;wma",
        "zip" => "7z;ace;arj;bz2;cab;gz;gzip;jar;r00;r01;r02;r03;r04;r05;r06;r07;r08;" +
            "r09;r10;r11;r12;r13;r14;r15;r16;r17;r18;r19;r20;r21;r22;r23;r24;r25;r26;r27;r28;r29;rar;tar;tgz;z;zip",
        "doc" => "asm;c;cc;chm;cpp;cs;css;csv;cxx;doc;docm;docx;dot;dotm;dotx;efu;epub;h;" +
            "hpp;htm;html;hxx;ini;java;js;json;lua;md;mht;mhtml;mobi;odp;ods;odt;ofd;" +
            "pdf;php;pl;potm;potx;ppam;pps;ppsm;ppsx;ppt;pptm;pptx;ps1xml;pssc;pub;py;" +
            "rtf;sldm;sldx;sql;tsv;txt;vb;vsd;wpd;wps;wri;xlam;xls;xlsb;xlsm;xlsx;xltm;xltx;xml;xsl",
        "exe" => "bat;cmd;exe;msi;msp;msu;ps1;scr;vbs",
        "image" or "pic" => "ani;apng;avif;avifs;bmp;bpg;cur;dds;gif;heic;heics;heif;heifs;hif;ico;jfi;" +
            "jfif;jif;jpe;jpeg;jpg;jxl;jxr;pcx;png;psb;psd;svg;tga;tif;tiff;wdp;webp;wmf",
        "video" => "3g2;3gp;3gp2;3gpp;amv;asf;asx;avi;bdmv;bik;d2v;divx;drc;dsa;dsm;dss;dsv;evo;" +
            "f4v;flc;fli;flic;flv;hdmov;ifo;ivf;m1v;m2p;m2t;m2ts;m2v;m4v;mkv;mod;mov;mp2v;" +
            "mp4;mp4v;mpe;mpeg;mpg;mpls;mpv2;mpv4;mts;ogm;ogv;ogx;pss;pva;qt;ram;ratdvd;" +
            "rm;rmm;rmvb;roq;rpm;smil;smk;swf;tod;tp;tpr;ts;tts;uvu;vob;vp6;webm;wm;wmp;wmv;wmx;wvx",
        _ => null
    };
}
