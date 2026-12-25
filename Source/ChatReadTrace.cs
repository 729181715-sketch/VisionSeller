
using System.Drawing;

namespace PddP014Capture;

internal sealed record ChatLineTrace(VisibleLine Line, string Stage, Point? SamplePoint = null, Color? Sample = null);

internal sealed class ChatReadTrace(Action<Bitmap, int>? preparedInput = null)
{
    public Action<Bitmap, int>? PreparedInput { get; } = preparedInput;
    public List<ChatLineTrace> Lines { get; } = [];
    public int UnknownBottom { get; set; }
    public Rectangle? LastRecognizedLine { get; set; }
    public int BottomAllowance { get; set; }
    public int ReusedHistoricalRows { get; set; }
    public ChatBaseline? Baseline { get; set; }
}

internal sealed record HistoricalChatRow(VisibleLine Line, Rectangle VisualBounds, string Pixels);

internal sealed record ChatBaseline(Rectangle Region, byte[] ImagePng, IReadOnlyList<ChatLineTrace> Lines,
    IReadOnlyList<RecognizedMessage> Bubbles, IReadOnlyList<HistoricalChatRow> UnknownRows)
{
    public HistoricalChatRow? FindUnknown(VisibleLine line) =>
        UnknownRows.FirstOrDefault(row => row.Line.Bounds == line.Bounds && row.Line.Text == line.Text);
}
