using BugManager.Helpers;
using BugManager.Services;
using BugManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace BugManager.Views;

/// <summary>
/// The open report. Its code builds the menus that depend on the report (a field's choices, a linked
/// pill's duplicate marks), runs the "Mark as duplicate of…" search, and handles pasting pictures and
/// Ctrl+Enter in the comment box. The pane's width and slide are the window's business.
/// </summary>
public sealed partial class ReportPane : UserControl
{
    /// <summary>Picture files a paste takes, with the type each is uploaded as.</summary>
    private static readonly Dictionary<string, string> PastableImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
    };

    public ReportPane() => InitializeComponent();

    private MainViewModel ViewModel => (MainViewModel)DataContext;

    // ------------------------------------------------------------------ fields

    /// <summary>
    /// Opens the menu for one of the pane's classification rows: every status, or every tag of the
    /// row's category, with the current ones ticked, and for a tag row a Remove at the bottom.
    /// Picking one sends the change straight away.
    /// </summary>
    private void OnDetailFieldClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DetailFieldViewModel field } anchor || ViewModel.DetailItem is not { } item || !field.CanEdit)
        {
            return;
        }

        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft };

        foreach (var option in field.Options)
        {
            var entry = new ToggleMenuFlyoutItem
            {
                Text = option.Label,
                IsChecked = option.IsCurrent,
                IsEnabled = !field.IsStatus || FumbblBugClient.WritableStatuses.Contains(option.Key),
            };

            var key = option.Key;
            entry.Click += async (_, _) =>
            {
                if (field.IsStatus)
                {
                    await ViewModel.SetStatusAsync(item, key);
                }
                else
                {
                    await ViewModel.SetCategoryTagAsync(item, field.Category!, key);
                }
            };

            menu.Items.Add(entry);
        }

        if (field.CanRemove)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var remove = new MenuFlyoutItem
            {
                Text = "Remove " + field.Title + " tag" + (field.Options.Count(option => option.IsCurrent) > 1 ? "s" : string.Empty),
                Icon = new FontIcon { Glyph = "" },
            };
            remove.Click += async (_, _) => await ViewModel.SetCategoryTagAsync(item, field.Category!, null);
            menu.Items.Add(remove);
        }

        menu.ShowAt(anchor);
    }

    // ------------------------------------------------------------------ duplicates

    /// <summary>The "Mark as duplicate of…" box opens empty, with the cursor in it.</summary>
    private void OnMarkDuplicateFlyoutOpened(object? sender, object e)
    {
        DuplicateSearchBox.Text = string.Empty;
        DuplicateCandidateList.ItemsSource = null;
        DuplicateSearchHint.Visibility = Visibility.Visible;
        DuplicateSearchBox.Focus(FocusState.Programmatic);
    }

    private void OnDuplicateSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (ViewModel.DetailItem is not { } item)
        {
            return;
        }

        var candidates = ViewModel.DuplicateCandidates(item.Id, DuplicateSearchBox.Text);
        DuplicateCandidateList.ItemsSource = candidates;
        DuplicateSearchHint.Text = DuplicateSearchBox.Text.Trim().Length == 0 ? "Type to find the report this one repeats." : "Nothing on the board matches.";
        DuplicateSearchHint.Visibility = candidates.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A report picked as the original: the box shuts and the confirm asks.</summary>
    private void OnDuplicateCandidateClick(object sender, ItemClickEventArgs e)
    {
        MarkDuplicateFlyout.Hide();
        if (e.ClickedItem is BugListItemViewModel original && ViewModel.DetailItem is { } item)
        {
            ViewModel.ConfirmMarkDuplicate(item, original);
        }
    }

    /// <summary>A linked report's pill, right-clicked: mark either one as the other's duplicate.</summary>
    private void OnLinkedPillRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (!ViewModel.CanEdit || sender is not FrameworkElement { DataContext: LinkedReportViewModel linked } pill || ViewModel.DetailItem is not { } item)
        {
            return;
        }

        var menu = new MenuFlyout();
        menu.Items.Add(MarkItem($"#{item.Id} duplicates {linked.Number}", item.Id, linked.Id, ""));
        menu.Items.Add(MarkItem($"{linked.Number} duplicates #{item.Id}", linked.Id, item.Id, null));
        menu.ShowAt(pill, e.GetPosition(pill));
        e.Handled = true;
    }

    /// <summary>A menu entry marking <paramref name="duplicateId"/> as a duplicate of <paramref name="originalId"/>; greyed out when it can't be.</summary>
    private MenuFlyoutItem MarkItem(string text, string duplicateId, string originalId, string? glyph)
    {
        var entry = new MenuFlyoutItem
        {
            Text = text,
            Icon = glyph is null ? null : new FontIcon { Glyph = glyph },
            IsEnabled = ViewModel.DescribeMarkProblem(duplicateId, originalId) is null,
        };
        entry.Click += async (_, _) => await ViewModel.MarkDuplicateAsync(duplicateId, originalId);
        return entry;
    }

    // ------------------------------------------------------------------ the comment box

    /// <summary>Ctrl+Enter in the comment box posts; a plain Enter is a new line.</summary>
    private void OnCommentBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter)
        {
            return;
        }

        if (NativeInput.IsCtrlDown)
        {
            e.Handled = true;
            if (ViewModel.PostCommentCommand.CanExecute(null))
            {
                ViewModel.PostCommentCommand.Execute(null);
            }
        }
    }

    /// <summary>
    /// A paste into the comment box (Ctrl+V, Shift+Insert or the menu). When the clipboard holds a
    /// picture — copied image files, or a copied bitmap such as a screenshot — the picture joins the
    /// comment instead; otherwise the text pastes as usual.
    /// </summary>
    private void OnCommentBoxPaste(object sender, TextControlPasteEventArgs e)
    {
        var content = Clipboard.GetContent();
        var files = content.Contains(StandardDataFormats.StorageItems);
        var bitmap = content.Contains(StandardDataFormats.Bitmap);
        if (!files && !bitmap)
        {
            return;
        }

        e.Handled = true;
        _ = PasteImagesAsync(content, files, bitmap);
    }

    private async Task PasteImagesAsync(DataPackageView content, bool files, bool bitmap)
    {
        try
        {
            var added = 0;
            if (files)
            {
                foreach (var file in (await content.GetStorageItemsAsync()).OfType<Windows.Storage.StorageFile>())
                {
                    if (PastableImageTypes.TryGetValue(Path.GetExtension(file.Name), out var type))
                    {
                        var data = await File.ReadAllBytesAsync(file.Path);
                        added += ViewModel.AddPendingImage(data, type, file.Name) is null ? 0 : 1;
                    }
                }
            }

            if (added == 0 && bitmap)
            {
                var reference = await content.GetBitmapAsync();
                using var stream = await reference.OpenReadAsync();
                added += ViewModel.AddPendingImage(await ToPngAsync(stream), "image/png") is null ? 0 : 1;
            }

            if (added == 0 && files)
            {
                ViewModel.CommentError = "Only PNG, JPEG and GIF pictures can be pasted.";
            }
        }
        catch (Exception ex)
        {
            // From a paste: anything escaping would take the app down.
            ViewModel.CommentError = "Couldn't paste that picture: " + ex.Message;
        }
    }

    /// <summary>A copied bitmap (often a BMP or DIB on the clipboard) re-encoded as PNG for the upload.</summary>
    private static async Task<byte[]> ToPngAsync(Windows.Storage.Streams.IRandomAccessStream source)
    {
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(source);
        using var pixels = await decoder.GetSoftwareBitmapAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied);
        using var output = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, output);
        encoder.SetSoftwareBitmap(pixels);
        await encoder.FlushAsync();

        var bytes = new byte[output.Size];
        output.Seek(0);
        using var reader = new Windows.Storage.Streams.DataReader(output);
        await reader.LoadAsync((uint)output.Size);
        reader.ReadBytes(bytes);
        return bytes;
    }
}
