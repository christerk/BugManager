using System.Collections.ObjectModel;
using BugManager.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BugManager.ViewModels;

/// <summary>
/// The Virtual tags settings page: the list of computed tags on the left of the page, and the one
/// picked open for editing — name, values, the two categories it reads, and its table.
/// </summary>
/// <remarks>
/// Edits are a draft until Apply (or closing the settings, if the draft is valid) puts them in force,
/// so a half-typed name doesn't flicker through the Group by menu. An invalid draft is kept, not
/// thrown away, and says what's wrong.
/// </remarks>
public sealed partial class VirtualTagsSettingsViewModel : ObservableObject
{
    private readonly Func<IReadOnlyList<VirtualTagDefinition>> _current;
    private readonly Action<IReadOnlyList<VirtualTagDefinition>> _apply;
    private readonly Func<IReadOnlyList<string>> _categories;
    private readonly Func<string, IReadOnlyList<string>> _valuesOf;

    public VirtualTagsSettingsViewModel(
        Func<IReadOnlyList<VirtualTagDefinition>> current,
        Action<IReadOnlyList<VirtualTagDefinition>> apply,
        Func<IReadOnlyList<string>> categories,
        Func<string, IReadOnlyList<string>> valuesOf)
    {
        _current = current;
        _apply = apply;
        _categories = categories;
        _valuesOf = valuesOf;
    }

    public ObservableCollection<VirtualTagEditorViewModel> Tags { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    private VirtualTagEditorViewModel? _selected;

    public bool HasSelection => Selected is not null;

    public bool HasTags => Tags.Count > 0;

    /// <summary>True once something differs from what's in force.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyCommand), nameof(RevertCommand))]
    private bool _isDirty;

    /// <summary>What happened last, or what's wrong with the draft.</summary>
    [ObservableProperty]
    private string _statusText = string.Empty;

    /// <summary>
    /// The settings opened: show what's in force, unless there's an unapplied draft, which stays —
    /// with the category lists brought up to date either way.
    /// </summary>
    public void Refresh()
    {
        if (!IsDirty)
        {
            Load();
            return;
        }

        foreach (var tag in Tags)
        {
            tag.RefreshCategories();
        }
    }

    private void Load()
    {
        var selectedName = Selected?.Name;
        Tags.Clear();
        foreach (var definition in _current())
        {
            Tags.Add(new VirtualTagEditorViewModel(definition, _categories, _valuesOf, MarkDirty));
        }

        Selected = Tags.FirstOrDefault(tag => tag.Name == selectedName) ?? Tags.FirstOrDefault();
        IsDirty = false;
        OnPropertyChanged(nameof(HasTags));
    }

    private void MarkDirty()
    {
        IsDirty = true;
        StatusText = string.Empty;
    }

    /// <summary>A new tag, set up as a priority table when the tracker has Complexity and Severity.</summary>
    [RelayCommand]
    private void Add()
    {
        var categories = _categories();
        string Pick(string wanted, int fallback) =>
            categories.FirstOrDefault(category => string.Equals(category, wanted, StringComparison.OrdinalIgnoreCase))
            ?? (categories.Count > fallback ? categories[fallback] : string.Empty);

        var name = "Priority";
        for (var n = 2; Tags.Any(tag => string.Equals(tag.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)) || categories.Contains(name, StringComparer.OrdinalIgnoreCase); n++)
        {
            name = "Priority " + n;
        }

        var definition = new VirtualTagDefinition
        {
            Name = name,
            Values = new[] { "Low", "Medium", "High" },
            RowCategory = Pick("Complexity", 0),
            ColumnCategory = Pick("Severity", 1),
        };

        var editor = new VirtualTagEditorViewModel(definition, _categories, _valuesOf, MarkDirty);
        Tags.Add(editor);
        Selected = editor;
        OnPropertyChanged(nameof(HasTags));
        MarkDirty();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Delete()
    {
        if (Selected is not { } doomed)
        {
            return;
        }

        var index = Tags.IndexOf(doomed);
        Tags.Remove(doomed);
        Selected = Tags.Count == 0 ? null : Tags[Math.Min(index, Tags.Count - 1)];
        OnPropertyChanged(nameof(HasTags));
        MarkDirty();
    }

    /// <summary>What's wrong with the draft, or null when it can go in force.</summary>
    public string? Problem()
    {
        var real = _categories();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tag in Tags)
        {
            var name = tag.Name.Trim();
            var label = name.Length > 0 ? "“" + name + "”" : "A virtual tag";
            if (name.Length == 0)
            {
                return "Every virtual tag needs a name.";
            }

            if (name.Contains('/'))
            {
                return label + ": a name can't contain “/”.";
            }

            if (string.Equals(name, MainViewModel.StatusAxis, StringComparison.OrdinalIgnoreCase) || real.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                return label + " is already a category on FUMBBL; pick another name.";
            }

            if (!names.Add(name))
            {
                return "Two virtual tags are called " + label + ".";
            }

            if (tag.ParsedValues.Count == 0)
            {
                return label + " needs at least one value.";
            }

            if (tag.RowCategory is not { Length: > 0 } || tag.ColumnCategory is not { Length: > 0 })
            {
                return label + " needs a category for the rows and one for the columns.";
            }

            if (string.Equals(tag.RowCategory, tag.ColumnCategory, StringComparison.OrdinalIgnoreCase))
            {
                return label + ": rows and columns need two different categories.";
            }
        }

        return null;
    }

    [RelayCommand(CanExecute = nameof(IsDirty))]
    private void Apply() => TryApply();

    /// <summary>Puts the draft in force if it's valid; says why not otherwise.</summary>
    public bool TryApply()
    {
        if (Problem() is { } problem)
        {
            StatusText = problem;
            return false;
        }

        var definitions = Tags.Select(tag => tag.ToDefinition()).ToList();
        _apply(definitions);
        IsDirty = false;
        StatusText = definitions.Count switch
        {
            0 => "No virtual tags now.",
            1 => "Applied: 1 virtual tag is on the board.",
            var n => $"Applied: {n} virtual tags are on the board.",
        };
        return true;
    }

    /// <summary>Closing the settings: a valid draft goes in force; an invalid one waits for next time.</summary>
    public void OnSettingsClosing()
    {
        if (IsDirty)
        {
            TryApply();
        }
    }

    [RelayCommand(CanExecute = nameof(IsDirty))]
    private void Revert()
    {
        Load();
        StatusText = "Back to what's in force.";
    }
}

/// <summary>One virtual tag being edited.</summary>
public sealed partial class VirtualTagEditorViewModel : ObservableObject
{
    /// <summary>How a cell's menu spells "no tag".</summary>
    public const string Blank = "—";

    private readonly Func<IReadOnlyList<string>> _categories;
    private readonly Func<string, IReadOnlyList<string>> _valuesOf;
    private readonly Action _changed;

    /// <summary>Every cell set so far, kept across changes of values or axes so a slip loses nothing.</summary>
    private readonly Dictionary<(string Row, string Column), string> _cells = new();

    private bool _loading = true;

    public VirtualTagEditorViewModel(VirtualTagDefinition definition, Func<IReadOnlyList<string>> categories, Func<string, IReadOnlyList<string>> valuesOf, Action changed)
    {
        _categories = categories;
        _valuesOf = valuesOf;
        _changed = changed;

        foreach (var (row, across) in definition.Cells)
        {
            foreach (var (column, value) in across)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    _cells[(row, column)] = value.Trim();
                }
            }
        }

        _name = definition.Name;
        _valuesText = string.Join(", ", definition.Values);
        RefreshCategories();
        _rowCategory = definition.RowCategory;
        _columnCategory = definition.ColumnCategory;
        EnsureListed(definition.RowCategory);
        EnsureListed(definition.ColumnCategory);
        RebuildTable();
        _loading = false;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    private string _name;

    /// <summary>The values, comma-separated, in column order.</summary>
    [ObservableProperty]
    private string _valuesText;

    [ObservableProperty]
    private string? _rowCategory;

    [ObservableProperty]
    private string? _columnCategory;

    /// <summary>The list's name for it.</summary>
    public string DisplayName => Name.Trim().Length > 0 ? Name.Trim() : "(no name)";

    /// <summary>Real categories to choose the axes from.</summary>
    public ObservableCollection<string> Categories { get; } = new();

    /// <summary>The values as typed, trimmed, without blanks or repeats.</summary>
    public IReadOnlyList<string> ParsedValues => ValuesText
        .Split(',')
        .Select(value => value.Trim())
        .Where(value => value.Length > 0 && value != Blank && !value.Contains('/'))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>What a cell can be set to: no tag, then each value.</summary>
    public IReadOnlyList<string> Choices { get; private set; } = new[] { Blank };

    /// <summary>The table's heading row: the column category's values, then "none".</summary>
    public ObservableCollection<string> ColumnHeaders { get; } = new();

    public ObservableCollection<VirtualTagRowViewModel> Rows { get; } = new();

    /// <summary>"Severity →" over the columns.</summary>
    public string ColumnCaption => (ColumnCategory ?? string.Empty) + " →";

    /// <summary>"Complexity ↓" beside the rows.</summary>
    public string RowCaption => (RowCategory ?? string.Empty) + " ↓";

    public bool HasTable => Rows.Count > 0 && ColumnHeaders.Count > 0;

    partial void OnNameChanged(string value) => Changed();

    partial void OnValuesTextChanged(string value)
    {
        RebuildTable();
        Changed();
    }

    partial void OnRowCategoryChanged(string? value)
    {
        RebuildTable();
        OnPropertyChanged(nameof(RowCaption));
        Changed();
    }

    partial void OnColumnCategoryChanged(string? value)
    {
        RebuildTable();
        OnPropertyChanged(nameof(ColumnCaption));
        Changed();
    }

    private void Changed()
    {
        if (!_loading)
        {
            _changed();
        }
    }

    /// <summary>Brings the category list up to date, keeping the chosen axes listed even if they've gone.</summary>
    public void RefreshCategories()
    {
        var fresh = _categories();
        foreach (var category in fresh.Where(category => !Categories.Contains(category, StringComparer.OrdinalIgnoreCase)))
        {
            Categories.Add(category);
        }

        foreach (var stale in Categories.Where(category => !fresh.Contains(category, StringComparer.OrdinalIgnoreCase)
                                                         && !string.Equals(category, RowCategory, StringComparison.OrdinalIgnoreCase)
                                                         && !string.Equals(category, ColumnCategory, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            Categories.Remove(stale);
        }

        if (!_loading)
        {
            RebuildTable();
        }
    }

    private void EnsureListed(string category)
    {
        if (category.Trim().Length > 0 && !Categories.Contains(category, StringComparer.OrdinalIgnoreCase))
        {
            Categories.Add(category);
        }
    }

    private IReadOnlyList<string> AxisValues(string? category) =>
        category is { Length: > 0 }
            ? VirtualTags.OrderByLevel(_valuesOf(category)).Append(VirtualTagDefinition.NoTag).ToList()
            : Array.Empty<string>();

    private static string Heading(string value) => value == VirtualTagDefinition.NoTag ? "(none)" : value;

    private void RebuildTable()
    {
        var values = ParsedValues;
        Choices = new[] { Blank }.Concat(values).ToList();
        OnPropertyChanged(nameof(Choices));

        var columns = AxisValues(ColumnCategory);
        ColumnHeaders.Clear();
        foreach (var column in columns)
        {
            ColumnHeaders.Add(Heading(column));
        }

        Rows.Clear();
        foreach (var row in AxisValues(RowCategory))
        {
            var cells = columns.Select(column => new VirtualTagCellViewModel(row, column, Choices, Current(row, column, values), values, SetCell)).ToList();
            Rows.Add(new VirtualTagRowViewModel(Heading(row), cells));
        }

        OnPropertyChanged(nameof(HasTable));
    }

    /// <summary>The cell's value if it's still one of the values, else blank.</summary>
    private string Current(string row, string column, IReadOnlyList<string> values) =>
        _cells.TryGetValue((row, column), out var value) && values.FirstOrDefault(known => string.Equals(known, value, StringComparison.OrdinalIgnoreCase)) is { } match
            ? match
            : Blank;

    private void SetCell(string row, string column, string value)
    {
        if (value == Blank || value.Length == 0)
        {
            _cells.Remove((row, column));
        }
        else
        {
            _cells[(row, column)] = value;
        }

        Changed();
    }

    public VirtualTagDefinition ToDefinition()
    {
        var values = ParsedValues;
        var cells = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var group in _cells
                     .Where(cell => values.Contains(cell.Value, StringComparer.OrdinalIgnoreCase))
                     .GroupBy(cell => cell.Key.Row, StringComparer.Ordinal))
        {
            cells[group.Key] = group.ToDictionary(cell => cell.Key.Column, cell => cell.Value, StringComparer.Ordinal);
        }

        return new VirtualTagDefinition
        {
            Name = Name.Trim(),
            Values = values,
            RowCategory = RowCategory?.Trim() ?? string.Empty,
            ColumnCategory = ColumnCategory?.Trim() ?? string.Empty,
            Cells = cells,
        };
    }

    public override string ToString() => DisplayName;
}

/// <summary>One row of a virtual tag's table: a value of the row category and its cells.</summary>
public sealed class VirtualTagRowViewModel
{
    public VirtualTagRowViewModel(string heading, IReadOnlyList<VirtualTagCellViewModel> cells)
    {
        Heading = heading;
        Cells = cells;
    }

    public string Heading { get; }

    public IReadOnlyList<VirtualTagCellViewModel> Cells { get; }
}

/// <summary>One cell: what a report with this row value and this column value gets.</summary>
public sealed partial class VirtualTagCellViewModel : ObservableObject
{
    private readonly IReadOnlyList<string> _values;
    private readonly Action<string, string, string> _set;

    public VirtualTagCellViewModel(string row, string column, IReadOnlyList<string> choices, string value, IReadOnlyList<string> values, Action<string, string, string> set)
    {
        Row = row;
        Column = column;
        Choices = choices;
        _values = values;
        _set = set;
        _value = value;
    }

    public string Row { get; }

    public string Column { get; }

    public IReadOnlyList<string> Choices { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Shade))]
    private string _value;

    /// <summary>
    /// Where the value sits among the values, 0 for the first to 1 for the last, for the cell's tint;
    /// -1 for no tag. Values are meant to run from least to most, so the table reads as a heat map.
    /// </summary>
    public double Shade
    {
        get
        {
            var index = _values.ToList().FindIndex(known => string.Equals(known, Value, StringComparison.OrdinalIgnoreCase));
            return index < 0 ? -1 : _values.Count == 1 ? 1 : (double)index / (_values.Count - 1);
        }
    }

    partial void OnValueChanged(string value)
    {
        // A ComboBox clears its selection (null) when its items are swapped out; that isn't a choice.
        if (value is not null)
        {
            _set(Row, Column, value);
        }
    }

    public override string ToString() => Row + "×" + Column + "=" + Value;
}
