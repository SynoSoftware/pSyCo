using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using Syno.SyCo.Models;

namespace Syno.SyCo.Services.Desktop;

internal sealed record ComparisonTool(string Program, ImmutableArray<string> Arguments = default)
{
    /// <summary>The tool that <paramref name="setting"/> names, with its arguments split at spaces outside double quotes.</summary>
    internal static ComparisonTool From(ComparisonProgram setting)
    {
        var arguments = ImmutableArray.CreateBuilder<string>();
        var argument = new StringBuilder();
        var quoted = false;
        var started = false;
        foreach (var character in setting.Arguments)
        {
            if (character == '"')
            {
                quoted = !quoted;
                started = true;
            }
            else if (char.IsWhiteSpace(character) && !quoted)
            {
                if (started)
                    arguments.Add(argument.ToString());
                argument.Clear();
                started = false;
            }
            else
            {
                argument.Append(character);
                started = true;
            }
        }
        if (started)
            arguments.Add(argument.ToString());
        return new(setting.Program, arguments.ToImmutable());
    }

    internal Task LaunchAsync(CompareTargets.Pair pair, CancellationToken cancellationToken) => Task.Run(() =>
    {
        var start = Prepare(pair);
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("The comparison tool did not start.");
    }, cancellationToken);

    internal ProcessStartInfo Prepare(CompareTargets.Pair pair)
    {
        if (!Path.IsPathFullyQualified(Program) || Program.AsSpan().IndexOfAny('\0', '"') >= 0)
            throw new ArgumentException("The comparison tool requires an absolute program path.", nameof(Program));
        if (!Path.IsPathFullyQualified(pair.Left) || !Path.IsPathFullyQualified(pair.Right) ||
            pair.Left.Contains('\0') || pair.Right.Contains('\0'))
            throw new ArgumentException("The comparison tool requires two absolute file paths.", nameof(pair));

        var start = new ProcessStartInfo
        {
            FileName = Program,
            WorkingDirectory = Path.GetDirectoryName(Program),
            UseShellExecute = false,
        };
        var hasLeft = false;
        var hasRight = false;
        if (!Arguments.IsDefaultOrEmpty)
        {
            foreach (var argument in Arguments)
            {
                if (argument.Contains('\0'))
                    throw new ArgumentException("A comparison tool argument contains a null character.", nameof(Arguments));
                var expanded = new StringBuilder(argument.Length);
                for (var at = 0; at < argument.Length; at++)
                {
                    if (argument[at] != '%' || at + 1 >= argument.Length)
                        expanded.Append(argument[at]);
                    else if (argument[at + 1] == '1')
                    {
                        expanded.Append(pair.Left);
                        hasLeft = true;
                        at++;
                    }
                    else if (argument[at + 1] == '2')
                    {
                        expanded.Append(pair.Right);
                        hasRight = true;
                        at++;
                    }
                    else
                    {
                        expanded.Append('%');
                        if (argument[at + 1] == '%')
                            at++;
                    }
                }
                start.ArgumentList.Add(expanded.ToString());
            }
        }
        if (!hasLeft)
            start.ArgumentList.Add(pair.Left);
        if (!hasRight)
            start.ArgumentList.Add(pair.Right);
        return start;
    }
}
