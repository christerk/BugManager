using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BugManager.ViewModels;

/// <summary>
/// The text sizes the settings panel controls, and every size derived from them. One instance lives
/// in the app's resources (<c>Type</c>), and text binds to it with
/// <c>FontSize="{Binding CardTitle, Source={StaticResource Type}}"</c>.
/// </summary>
/// <remarks>
/// <para>
/// Why not styles: a WinUI <c>Setter</c> can't hold a binding, and a <c>StaticResource</c> size is
/// read once at load, so a style's font size can't follow a slider. A binding whose source is an
/// app-level object can — and it works the same inside data templates, which can't see the window's
/// view model.
/// </para>
/// <para>
/// Two knobs rather than one per style: the board (cards and column headings) and the report pane
/// (body, comments and their furniture). Each derived size keeps the proportion the app's type ramp
/// had at the default of 15, and line heights grow with their text so leading stays comfortable.
/// </para>
/// </remarks>
public sealed partial class TypeScale : ObservableObject
{
    public const double DefaultSize = 15;

    public const double MinSize = 12;

    public const double MaxSize = 24;

    private double _boardSize = DefaultSize;

    private double _readingSize = DefaultSize;

    /// <summary>Base size for the board. Clamped to <see cref="MinSize"/>–<see cref="MaxSize"/>.</summary>
    public double BoardSize
    {
        get => _boardSize;
        set
        {
            if (SetProperty(ref _boardSize, Clamp(value)))
            {
                RaiseAll();
            }
        }
    }

    /// <summary>Base size for the report pane. Clamped to <see cref="MinSize"/>–<see cref="MaxSize"/>.</summary>
    public double ReadingSize
    {
        get => _readingSize;
        set
        {
            if (SetProperty(ref _readingSize, Clamp(value)))
            {
                RaiseAll();
            }
        }
    }

    // Board.
    public double CardTitle => _boardSize + 1;

    public double CardTitleLineHeight => Math.Round(CardTitle * 1.375);

    public double CardMeta => Math.Max(10, _boardSize - 2);

    public double ColumnHeader => _boardSize;

    /// <summary>
    /// A board column's width: 320 at the default size, growing with the text so a card's status line
    /// (status, score, comments, date) still fits on one line instead of clipping at the edge.
    /// </summary>
    public double ColumnWidth => Math.Round(320 * _boardSize / DefaultSize);

    // Report pane.
    public double Reading => _readingSize;

    public double ReadingLineHeight => Math.Round(_readingSize * 1.47);

    public double Strong => _readingSize;

    public double StrongLineHeight => Math.Round(_readingSize * 1.4);

    public double PaneMeta => Math.Max(10, _readingSize - 2);

    /// <summary>The pane's field labels ("Complexity"), wide enough for the longest at any size.</summary>
    public double FieldLabelWidth => Math.Round(96 * _readingSize / DefaultSize);

    /// <summary>One field of the pane's classification, label and value, so the columns grow with the text.</summary>
    public double FieldWidth => Math.Round(290 * _readingSize / DefaultSize);

    /// <summary>Tag-change entries in the thread: a step below the meta text, so they recede.</summary>
    public double PaneNote => Math.Max(10, _readingSize - 3);

    public double SectionHeader => _readingSize;

    public double DetailTitle => Math.Round(_readingSize * 26 / 15);

    public double DetailTitleLineHeight => Math.Round(DetailTitle * 1.385);

    /// <summary>The slider's caption, e.g. "15 px".</summary>
    public string BoardSizeLabel => _boardSize.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " px";

    public string ReadingSizeLabel => _readingSize.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " px";

    /// <summary>Back to the sizes the app ships with.</summary>
    public void Reset()
    {
        BoardSize = DefaultSize;
        ReadingSize = DefaultSize;
    }

    /// <summary>Applies remembered sizes; a missing one keeps its default.</summary>
    public void Apply(double? boardSize, double? readingSize)
    {
        if (boardSize is { } board)
        {
            BoardSize = board;
        }

        if (readingSize is { } reading)
        {
            ReadingSize = reading;
        }
    }

    private static double Clamp(double value) =>
        double.IsFinite(value) ? Math.Clamp(Math.Round(value), MinSize, MaxSize) : DefaultSize;

    /// <summary>
    /// Every derived size depends on a base, so a change re-announces the lot — by name, rather than
    /// with the empty "everything" name, which not every binding engine honours.
    /// </summary>
    private void RaiseAll()
    {
        foreach (var name in DerivedNames)
        {
            OnPropertyChanged(new PropertyChangedEventArgs(name));
        }
    }

    private static readonly string[] DerivedNames =
    {
        nameof(CardTitle), nameof(CardTitleLineHeight), nameof(CardMeta), nameof(ColumnHeader), nameof(ColumnWidth),
        nameof(Reading), nameof(ReadingLineHeight), nameof(Strong), nameof(StrongLineHeight),
        nameof(PaneMeta), nameof(PaneNote), nameof(SectionHeader), nameof(DetailTitle), nameof(DetailTitleLineHeight),
        nameof(BoardSizeLabel), nameof(ReadingSizeLabel),
    };
}
