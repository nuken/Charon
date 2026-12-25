using System.Text.RegularExpressions;

namespace Charon.Diagnostics;

/// <summary>
/// Collapses runs of near-identical log lines (e.g. FFmpeg's "Non-monotonic DTS" burst at stream
/// start). Two lines are "similar" when they match after hex addresses and numbers are masked out.
/// The first line of a run is logged; repeats are counted and reported as one summary line when a
/// different line arrives, when <see cref="Flush"/> is called, or every <see cref="MaxRun"/> repeats
/// so an ongoing problem still shows up in the log. Not thread-safe: use one instance per reader.
/// </summary>
internal sealed partial class RepeatLineCollapser(Action<string> log, string prefix)
{
    private const int MaxRun = 500;

    private string? _lastShape;
    private string? _lastLine;
    private int _suppressed;

    public void Add(string line)
    {
        var shape = Shape(line);
        if (shape == _lastShape)
        {
            _lastLine = line;
            if (++_suppressed >= MaxRun) Flush();
            return;
        }

        Flush();
        _lastShape = shape;
        log(prefix + line);
    }

    /// <summary>Writes the pending summary, if any. Call when the stream ends.</summary>
    public void Flush()
    {
        if (_suppressed == 0) return;
        log($"{prefix}(suppressed {_suppressed} similar; last: {_lastLine})");
        _suppressed = 0;
    }

    private static string Shape(string line) => Number().Replace(HexAddress().Replace(line, "#"), "#");

    [GeneratedRegex(@"0x[0-9a-fA-F]+|\b[0-9a-fA-F]{8,}\b")]
    private static partial Regex HexAddress();

    [GeneratedRegex(@"-?\d+(\.\d+)?")]
    private static partial Regex Number();
}
