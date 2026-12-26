namespace FsCopilot.Simulation.Pmdg;

using System.Runtime.InteropServices;

/// <summary>
/// Matches the official PMDG 777X SDK SimConnect Client Data Area layout:
///   PMDG_777X_CDU_0 / PMDG_777X_CDU_1 / PMDG_777X_CDU_2
///   Cells[24][14] (column-major, 3 bytes per cell = 1008 bytes) + 1 byte Powered = 1009 bytes.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct PmdgCduRawScreen
{
    public const int Columns = 24;
    public const int Rows = 14;
    public const int BytesPerCell = 3;
    public const int CellBytesLength = Columns * Rows * BytesPerCell; // 1008
    public const int TotalSize = CellBytesLength + 1; // 1009

    [MarshalAs(UnmanagedType.ByValArray, SizeConst = CellBytesLength)]
    public byte[]? Cells;

    public byte Powered;
}

public sealed record PmdgCduSnapshot(
    int CduIndex,
    bool Powered,
    string PageTitle,
    string Scratchpad,
    string[] Lines,
    ulong ScreenHash,
    ulong PageHash);

public static class PmdgCduScreen
{
    public static readonly string[] AreaNames =
    [
        "PMDG_777X_CDU_0",
        "PMDG_777X_CDU_1",
        "PMDG_777X_CDU_2"
    ];

    public static string GetCduLabel(int index) => index switch
    {
        0 => "CDU-L",
        1 => "CDU-R",
        2 => "CDU-C",
        _ => $"CDU-{index}"
    };

    public static PmdgCduSnapshot Parse(int cduIndex, in PmdgCduRawScreen raw)
    {
        var powered = raw.Powered != 0;
        var lines = new string[PmdgCduRawScreen.Rows];

        if (!powered || raw.Cells is null || raw.Cells.Length < PmdgCduRawScreen.CellBytesLength)
        {
            Array.Fill(lines, string.Empty);
            var offHash = ComputeTextHash(powered, lines);
            return new(cduIndex, powered, string.Empty, string.Empty, lines, offHash, offHash);
        }

        Span<char> rowBuf = stackalloc char[PmdgCduRawScreen.Columns];

        for (var row = 0; row < PmdgCduRawScreen.Rows; row++)
        {
            for (var col = 0; col < PmdgCduRawScreen.Columns; col++)
            {
                // PMDG SDK stores Cells[CDU_COLUMNS][CDU_ROWS] in column-major order
                var offset = (col * PmdgCduRawScreen.Rows + row) * PmdgCduRawScreen.BytesPerCell;
                var symbol = raw.Cells[offset];
                rowBuf[col] = symbol is >= 32 and <= 126 ? (char)symbol : ' ';
            }

            lines[row] = new string(rowBuf).Trim();
        }

        var title = lines[0];
        var scratchpad = lines[PmdgCduRawScreen.Rows - 1];
        var screenHash = ComputeTextHash(powered, lines);
        var pageHash = ComputeTextHash(powered, [title]);

        return new(cduIndex, powered, title, scratchpad, lines, screenHash, pageHash);
    }

    /// <summary>
    /// Encodes 14 text rows into the exact column-major PMDG 777X CDU binary buffer (primarily for tests/tooling).
    /// </summary>
    public static PmdgCduRawScreen BuildRaw(bool powered, IReadOnlyList<string> rows)
    {
        var cells = new byte[PmdgCduRawScreen.CellBytesLength];
        for (var i = 0; i < PmdgCduRawScreen.Columns * PmdgCduRawScreen.Rows; i++)
            cells[i * PmdgCduRawScreen.BytesPerCell] = (byte)' ';

        var rowCount = Math.Min(rows.Count, PmdgCduRawScreen.Rows);
        for (var row = 0; row < rowCount; row++)
        {
            var line = rows[row] ?? string.Empty;
            var colCount = Math.Min(line.Length, PmdgCduRawScreen.Columns);
            for (var col = 0; col < colCount; col++)
            {
                var offset = (col * PmdgCduRawScreen.Rows + row) * PmdgCduRawScreen.BytesPerCell;
                cells[offset] = (byte)line[col];
            }
        }

        return new PmdgCduRawScreen
        {
            Cells = cells,
            Powered = powered ? (byte)1 : (byte)0
        };
    }

    private static ulong ComputeTextHash(bool powered, IReadOnlyList<string> lines)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;

        var hash = offsetBasis;
        hash ^= (byte)(powered ? 1 : 0);
        hash *= prime;

        foreach (var line in lines)
        {
            foreach (var ch in line)
            {
                hash ^= (byte)(ch & 0xFF);
                hash *= prime;
                hash ^= (byte)((ch >> 8) & 0xFF);
                hash *= prime;
            }

            hash ^= (byte)'\n';
            hash *= prime;
        }

        return hash;
    }
}
