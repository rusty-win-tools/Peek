using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Pdf;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;

namespace RustyPreview;

public sealed partial class MainWindow
{
    private sealed class Surface
    {
        public readonly Grid Navigation = new();
        public readonly TextBlock Name = Heading("");
        public readonly TextBlock Status = RustyUi.Cell("", muted: true);
        public readonly TextBlock Counter = RustyUi.Cell("", numeric: true, muted: true);
        public readonly Button Back = IconButton("\uE76B", "Previous file"), Forward = IconButton("\uE76C", "Next file");
        public readonly TextBox Filter = new() { PlaceholderText = "Filter lines or rows (Ctrl+F)", MaxLength = 240 };
        public readonly TextBlock Matches = RustyUi.Cell("", numeric: true, muted: true);
        public readonly Button PreviousRows = IconButton("\uE76B", "Previous rows"), NextRows = IconButton("\uE76C", "More rows");
        public readonly Grid RowBar = new();
        public readonly ContentControl LineOptions = new();
        public int RowPage;
        public bool WrapLines, HexRows;
        public readonly ContentControl Tools = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        public readonly Border Frame = new() { Padding = new Thickness(10) };
        public readonly ContentControl Body = new()
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
        };
        public readonly ProgressBar Loading = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed };
    }

    private readonly Surface normal = new(), hex = new(), info = new();
    private Surface ActiveSurface => hostIndex == 2 ? hex : normal;
    private readonly ListView queue = new();
    private readonly Border queueFrame = new() { Style = StyleFor("Card"), Padding = new Thickness(8) };
    private readonly Border details = new();
    private readonly Panel detailActions = RustyUi.Toolbar();
    private readonly Panel queueActions = RustyUi.Toolbar();
    private readonly Border noQueue = RustyUi.Empty("\uE8FD", "The queue is empty", "Add local files or a folder, or drop them here. The queue is kept in memory only.");
    private readonly TextBlock queueHint = Caption("Open or drop files to start.");
    private readonly ToggleSwitch shortcut = new() { Header = "Explorer shortcut · Ctrl+Alt+Space" };
    private readonly DispatcherTimer shortcutTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly SemaphoreSlim previewGate = new(1, 1);
    private readonly List<string> paths = [];
    private int index = -1, generation, viewRequest, queueVersion;
    private long revision;
    private bool updating, hotkeyBusy, canFilter, checkingInputs;
    private (string Path, string Summary)? lastPreview;
    private string? Selected => index >= 0 && index < paths.Count ? paths[index] : null;
    private MediaPlayer? player;
    private MediaSource? source;
    private IRandomAccessStream? opened;
    private PdfDocument? pdf;
    private uint pdfPage;
    private bool rendering;

    private static TextBlock Text(string value) => new() { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };

    private static StackPanel Strip(params FrameworkElement[] elements)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Spacing = 8 };
        foreach (var control in elements) line.Children.Add(control);
        return line;
    }

    private static Grid Stack(int fill, params FrameworkElement[] controls)
    {
        var grid = new Grid { RowSpacing = 8 };
        for (int i = 0; i < controls.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = i == fill ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow(controls[i], i);
            grid.Children.Add(controls[i]);
        }
        return grid;
    }

    private Grid Header(Surface target)
    {
        target.Name.TextTrimming = TextTrimming.CharacterEllipsis;
        target.Back.Click += (_, _) => Move(-1);
        target.Forward.Click += (_, _) => Move(1);
        var reload = IconButton("\uE72C", "Reload selected item (F5)");
        reload.Click += (_, _) => Reload();
        var position = Strip(target.Back, target.Counter, target.Forward);
        position.Spacing = 4;
        var title = new StackPanel { Spacing = 2, Children = { target.Name } };
        if (target != info) title.Children.Add(target.Status);
        var actions = Strip(reload);
        if (target != info)
        {
            var copy = IconButton("\uE8C8", "Copy full path");
            var inspect = IconButton("\uE946", "Show file details");
            copy.Click += async (_, _) => await GuardAsync(CopyPath);
            inspect.Click += (_, _) => GoTo(1);
            actions.Children.Add(copy);
            actions.Children.Add(inspect);
        }
        target.Navigation.Children.Add(Row(position, title, actions));
        return target.Navigation;
    }

    private Grid Viewer(Surface target)
    {
        AutomationProperties.SetName(target.Filter, "Filter preview rows");
        var paging = Strip(target.LineOptions, target.PreviousRows, target.Matches, target.NextRows);
        target.RowBar.Children.Add(Row(new FontIcon { Glyph = "\uE721", FontSize = 16 }, target.Filter, paging));
        target.PreviousRows.Click += async (_, _) => await GuardAsync(() => ReadPage(target.RowPage - 1));
        target.NextRows.Click += async (_, _) => await GuardAsync(() => ReadPage(target.RowPage + 1));
        target.Filter.TextChanged += (_, _) =>
        {
            if (!canFilter) return;
            viewRequest++;
            debounce.Stop();
            debounce.Start();
        };
        target.Frame.Child = target.Body;
        target.Loading.VerticalAlignment = VerticalAlignment.Top;
        return Stack(2, Header(target), target.Tools, new Grid { Children = { target.Frame, target.Loading } });
    }

    private void BuildPages()
    {
        ReceivePathsAsync = inputs => Open(inputs, hostIndex == 3, hostIndex == 2, true);
        AddPage("Preview", "\uE890", Viewer(normal), Load, RustyUi.Toolbar(ActionButton("Open files", PickFiles, true), ActionButton("Open folder", PickFolder)));
        detailActions.Children.Add(ActionButton("Copy path", CopyPath));
        detailActions.Children.Add(ActionButton("Show in Explorer", () => Reveal(Selected)));
        AddPage("Details", "\uE946", Stack(1, Header(info), new ScrollViewer { Content = details }), LoadDetails, detailActions);
        AddPage("Hex view", "\uE943", Viewer(hex), Load, ActionButton("Open files", PickFiles));
        AutomationProperties.SetName(queue, "Preview queue");
        queue.DoubleTapped += (_, _) => Choose(queue.SelectedIndex);
        queue.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) { e.Handled = true; Choose(queue.SelectedIndex); } };
        queueActions.Children.Add(ActionButton("Preview", () => { Choose(queue.SelectedIndex); return Task.CompletedTask; }, true));
        queueActions.Children.Add(ActionButton("Show in Explorer", () => Reveal(queue.SelectedIndex < 0 ? null : paths[queue.SelectedIndex])));
        queueActions.Children.Add(ActionButton("Remove", Remove));
        queueActions.Children.Add(ActionButton("Clear queue", ClearQueue));
        queueFrame.Child = queue;
        var queueGrid = Stack(1, queueHint, new Grid { Children = { queueFrame, noQueue } }, queueActions);
        AddPage("Queue", "\uE8FD", queueGrid, ShowQueue, RustyUi.Toolbar(ActionButton("Add files", PickFiles), ActionButton("Add folder", PickFolder)));
        AddPage("Quick look", "\uE897", QuickLook(), LeaveViewer);
        shortcut.Toggled += async (_, _) => await GuardAsync(ToggleShortcut);
        shortcutTimer.Tick += async (_, _) => await GuardAsync(CheckShortcut);
        debounce.Tick += async (_, _) => { debounce.Stop(); await GuardAsync(() => ReadPage(0)); };
        AddAccelerator(VirtualKey.O, VirtualKeyModifiers.Control, async () => await GuardAsync(PickFiles));
        AddAccelerator(VirtualKey.F5, VirtualKeyModifiers.None, Reload);
        AddAccelerator(VirtualKey.F, VirtualKeyModifiers.Control, () =>
        {
            if (!canFilter) return;
            ActiveSurface.Filter.Focus(FocusState.Keyboard);
            ActiveSurface.Filter.SelectAll();
        });
        Root.PreviewKeyDown += FileKey;
        Root.AllowDrop = true;
        Root.DragOver += (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Preview locally";
            e.Handled = true;
        };
        Root.Drop += async (_, e) =>
        {
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
            var wait = e.GetDeferral();
            e.Handled = true;
            try
            {
                await GuardAsync(async () =>
                {
                    var items = await e.DataView.GetStorageItemsAsync();
                    await Open(items.Select(i => i.Path), hostIndex == 3, hostIndex == 2);
                });
            }
            finally { wait.Complete(); }
        };
    }

    private static Grid Property(string key, string value, bool numeric = false)
    {
        var label = Caption(key);
        label.TextWrapping = TextWrapping.Wrap;
        var reading = RustyUi.Cell(value, numeric);
        reading.TextWrapping = TextWrapping.Wrap;
        reading.TextTrimming = TextTrimming.None;
        reading.IsTextSelectionEnabled = true;
        return RustyUi.Cells((label, 1), (reading, 1.65));
    }

    private ScrollViewer QuickLook()
    {
        var integration = Card(Stack(-1, shortcut,
            Text("While Peek is running, select files in the foreground File Explorer tab and press Ctrl+Alt+Space. This replaces the in-memory queue. Nothing is registered on startup.")));
        var navigation = Card(Stack(-1, Heading("Navigate"), Property("Ctrl+O", "Choose files"), Property("F5", "Reload"),
            Property("Left / Right", "Switch files"), Property("Page Up / Down", "Switch PDF pages"),
            Property("Ctrl+F", "Filter text and tables"), Property("Space", "Play or pause media"), Property("Esc", "Pause and minimize")));
        var privacy = Card(Stack(-1, Heading("Read-only previews"),
            Text("Inspect text, images, PDFs, audio, video, spreadsheets, documents, archives and folders without launching associated apps. Office macros never run. Archive entries are not extracted.")));
        var limits = Card(Stack(-1, Heading("Preview limits"), Property("Queue", "256 local items", true),
            Property("Text", "2 MiB or 50,000 lines", true), Property("Table or folder", "5,000 entries", true),
            Property("Raster image", "96 MiB and 32 MP", true), Property("SVG", "4 MiB", true),
            Property("Document XML", "8 MiB", true),
            Text("For unsupported or oversized formats, open the file in Hex view to inspect the first 128 KiB.")));
        return new ScrollViewer { Content = RustyUi.Pair(Stack(-1, integration, navigation), Stack(-1, privacy, limits), 660) };
    }

    private async void FileKey(object sender, KeyRoutedEventArgs e)
    {
        if (hostDialog || hostClosing || FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox or NumberBox) return;
        if (e.Key == VirtualKey.Escape && AppWindow.Presenter is OverlappedPresenter presenter)
        {
            e.Handled = true;
            player?.Pause();
            presenter.Minimize();
        }
        if (hostIndex is not (0 or 1 or 2)) return;
        if (e.Key == VirtualKey.Left || e.Key == VirtualKey.Right)
        {
            e.Handled = true;
            Move(e.Key == VirtualKey.Left ? -1 : 1);
        }
        else if (pdf != null && e.Key is VirtualKey.PageUp or VirtualKey.PageDown)
        {
            e.Handled = true;
            await GuardAsync(() => RenderPdf((int)pdfPage + (e.Key == VirtualKey.PageUp ? -1 : 1)));
        }
        else if (player != null && e.Key == VirtualKey.Space)
        {
            e.Handled = true;
            if (player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) player.Pause();
            else player.Play();
        }
    }

    private async Task ToggleShortcut()
    {
        if (updating) return;
        shortcutTimer.Stop();
        try
        {
            await CallAsync(new { op = "shortcut", enabled = shortcut.IsOn });
            if (!hostClosing && shortcut.IsOn) shortcutTimer.Start();
        }
        catch
        {
            updating = true;
            shortcut.IsOn = false;
            updating = false;
            throw;
        }
    }

    private async Task CheckShortcut()
    {
        if (hotkeyBusy || checkingInputs || hostDialog || !shortcut.IsOn) return;
        hotkeyBusy = true;
        try
        {
            var selected = await CallAsync(new { op = "selection" });
            if (selected.GetArrayLength() == 0 || hostClosing || !shortcut.IsOn) return;
            await Open(selected.EnumerateArray().Select(x => x.GetString()!), false);
            if (hostClosing) return;
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter) presenter.Restore();
            Activate();
        }
        finally { hotkeyBusy = false; }
    }

    private async Task PickFiles()
    {
        var picker = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd);
        picker.FileTypeFilter.Add("*");
        var selected = await picker.PickMultipleFilesAsync();
        if (selected.Count > 0) await Open(selected.Select(x => x.Path), hostIndex == 3, hostIndex == 2);
    }

    private async Task PickFolder()
    {
        if (await OpenFolderAsync() is { } path) await Open(new[] { path }, hostIndex == 3);
    }

    private async Task Open(IEnumerable<string> items, bool append, bool raw = false, bool handoff = false)
    {
        if (checkingInputs) throw new InvalidOperationException("Wait for Peek to finish checking the selection.");
        checkingInputs = true;
        try
        {
            int version = queueVersion;
            var added = items.Take(257).ToArray();
            var check = new { op = "checkInputs", paths = added, existing = append ? paths.Count : 0, raw };
            await CallAsync(check);
            if (handoff && !append && paths.Count > 0)
            {
                if (!await ConfirmAsync("Replace this queue?", $"Replace {paths.Count} in-memory items with {added.Length} reviewed items? The files themselves will not change.", "Replace queue")) return;
                await CallAsync(check);
            }
            if (hostClosing || queueVersion != version) return;
            if (!append) paths.Clear();
            index = paths.Count;
            paths.AddRange(added);
            queueVersion++;
            GoTo(raw ? 2 : 0);
        }
        finally { checkingInputs = false; }
    }

    private async Task OpenChild(string path)
    {
        int present = paths.IndexOf(path);
        if (present >= 0) { Choose(present); return; }
        if (paths.Count < 256) { await Open(new[] { path }, true); return; }
        int version = queueVersion;
        await CallAsync(new { op = "checkInputs", paths = new[] { path } });
        if (version == queueVersion && await ConfirmAsync("Queue full", $"Remove the oldest item from the queue and preview {Path.GetFileName(path)}?", "Replace oldest") && version == queueVersion)
        {
            await CallAsync(new { op = "checkInputs", paths = new[] { path } });
            if (hostClosing || version != queueVersion) return;
            paths.RemoveAt(0);
            paths.Add(path);
            queueVersion++;
            Choose(paths.Count - 1);
        }
    }

    private void Reload()
    {
        if (Selected != null && hostIndex is 0 or 1 or 2) GoTo(hostIndex);
    }

    private void Choose(int i)
    {
        if (i < 0 || i >= paths.Count) return;
        index = i;
        GoTo(0);
    }

    private void Move(int amount)
    {
        if (index + amount < 0 || index + amount >= paths.Count) return;
        index += amount;
        GoTo(hostIndex);
    }

    private Task ShowQueue()
    {
        StopViewer();
        queue.Items.Clear();
        for (int i = 0; i < paths.Count; i++)
        {
            string path = paths[i];
            var name = Path.GetFileName(path);
            var number = RustyUi.Cell($"{i + 1:N0}", numeric: true, muted: true);
            number.Width = 32;
            var title = RustyUi.Cell(name.Length == 0 ? path : name);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var item = new StackPanel { Spacing = 3, Children = { title } };
            if (name.Length > 0) item.Children.Add(Caption(path));
            var row = new ListViewItem
            {
                Style = StyleFor("ResultItem"),
                Content = Row(number, item, i == index ? RustyUi.Badge("Current") : new Grid())
            };
            ToolTipService.SetToolTip(row, path);
            AutomationProperties.SetName(row, $"{i + 1} of {paths.Count}, {path}{(i == index ? ", current" : "")}");
            var menu = new MenuFlyout();
            menu.Opening += (_, _) => queue.SelectedItem = row;
            var preview = new MenuFlyoutItem { Text = "Preview" };
            var reveal = new MenuFlyoutItem { Text = "Show in Explorer" };
            var remove = new MenuFlyoutItem { Text = "Remove from queue" };
            preview.Click += (_, _) => Choose(queue.SelectedIndex);
            reveal.Click += async (_, _) => await GuardAsync(() => Reveal(path));
            remove.Click += async (_, _) => await GuardAsync(Remove);
            menu.Items.Add(preview);
            menu.Items.Add(reveal);
            menu.Items.Add(remove);
            row.ContextFlyout = menu;
            queue.Items.Add(row);
        }
        queue.SelectedIndex = index;
        if (queue.SelectedItem != null) queue.ScrollIntoView(queue.SelectedItem);
        queueHint.Text = $"{paths.Count:N0} of 256 items   ·   Enter or double-click to preview   ·   In memory only";
        queueHint.Visibility = queueFrame.Visibility = queueActions.Visibility = ShowIf(paths.Count > 0);
        noQueue.Visibility = ShowIf(paths.Count == 0);
        return Task.CompletedTask;
    }

    private async Task Remove()
    {
        if (queue.SelectedIndex < 0) throw new InvalidOperationException("Choose an item to remove.");
        int removed = queue.SelectedIndex;
        paths.RemoveAt(removed);
        queueVersion++;
        if (removed < index || index >= paths.Count) index--;
        await ShowQueue();
        await CallAsync(new { op = "clear" });
    }

    private async Task ClearQueue()
    {
        if (paths.Count == 0 || !await ConfirmAsync("Clear the queue?",
            $"Remove all {paths.Count} references from Peek? Files will not change.", "Clear queue")) return;
        paths.Clear();
        queueVersion++;
        lastPreview = null;
        index = -1;
        await ShowQueue();
        details.Child = null;
        normal.Name.Text = hex.Name.Text = "";
        await CallAsync(new { op = "clear" });
    }

    private Task CopyPath()
    {
        var data = new DataPackage();
        data.SetText(Selected ?? throw new InvalidOperationException("Choose an item first."));
        Clipboard.SetContent(data);
        Notify("Path copied.");
        return Task.CompletedTask;
    }

    private async Task Reveal(string? path)
    {
        if (path == null) throw new InvalidOperationException("Choose an item first.");
        var data = await CallAsync(new { op = "native", path });
        try
        {
            bool shown;
            if (data.GetProperty("folder").GetBoolean())
            {
                shown = await Launcher.LaunchFolderAsync(await StorageFolder.GetFolderFromPathAsync(path));
            }
            else
            {
                var file = await StorageFile.GetFileFromPathAsync(path);
                var options = new FolderLauncherOptions();
                options.ItemsToSelect.Add(file);
                shown = await Launcher.LaunchFolderAsync(await file.GetParentAsync(), options);
            }
            if (!shown) Notify("Explorer could not display this location.", InfoBarSeverity.Warning);
        }
        finally { await CallAsync(new { op = "release", revision = data.GetProperty("revision").GetInt64() }); }
    }

    private async Task LoadDetails()
    {
        StopViewer();
        UpdateHeader(info);
        detailActions.Visibility = ShowIf(Selected != null);
        if (Selected is not { } path)
        {
            details.Child = RustyUi.Empty("\uE946", "No item selected", "Press Ctrl+O or drop files or folders here to inspect their properties.");
            return;
        }
        details.Child = new ProgressRing { IsActive = true };
        int request = generation;
        JsonElement item;
        try { item = await CallAsync(new { op = "info", path }); }
        catch (Exception error)
        {
            if (request == generation) details.Child = RustyUi.Empty("\uE946", "Properties unavailable", error.Message);
            return;
        }
        if (request != generation) return;
        bool folder = item.GetProperty("folder").GetBoolean();
        var location = new StackPanel { Spacing = 10, Children = { RustyUi.Badge(folder ? "Folder" : "File"), Text(path) } };
        if (lastPreview is { } last && last.Path == path)
            location.Children.Add(RustyUi.Inset(Stack(-1, Caption("Last preview"), Text(last.Summary))));
        var properties = new StackPanel { Spacing = 10, Children =
        {
            Heading("Properties"),
            Property("Entry size", item.GetProperty("size").ToString(), true),
            Property("Bytes", $"{item.GetProperty("bytes").GetInt64():N0}", true),
            Property("Modified", item.GetProperty("modified").ToString()),
            Property("Created", item.GetProperty("created").ToString()),
            Property("Read-only", item.GetProperty("readonly").GetBoolean() ? "Yes" : "No")
        } };
        if (folder) properties.Children.Add(Text("Entry size does not include the files in this folder."));
        details.Child = RustyUi.Pair(Card(location), Card(properties), 650);
    }

    private Task LeaveViewer() { StopViewer(); return Task.CompletedTask; }

    private void StopViewer()
    {
        generation++;
        viewRequest++;
        debounce.Stop();
        canFilter = false;
        normal.Body.Content = hex.Body.Content = null;
        normal.Tools.Content = hex.Tools.Content = null;
        normal.LineOptions.Content = hex.LineOptions.Content = null;
        player?.Pause();
        player?.Dispose();
        player = null;
        source?.Dispose();
        source = null;
        opened?.Dispose();
        opened = null;
        pdf = null;
        manualZoom = null;
        rendering = false;
    }

    private void UpdateHeader(Surface target)
    {
        target.Navigation.Visibility = ShowIf(Selected != null);
        target.Back.IsEnabled = index > 0;
        target.Forward.IsEnabled = index + 1 < paths.Count;
        target.Counter.Text = paths.Count > 0 ? $"{index + 1} / {paths.Count}" : "";
        string name = Path.GetFileName(Selected) ?? "";
        target.Name.Text = name.Length == 0 ? Selected ?? "" : name;
        ToolTipService.SetToolTip(target.Name, Selected);
    }

    private async Task Load()
    {
        StopViewer();
        var target = ActiveSurface;
        int request = generation;
        target.Filter.Text = "";
        UpdateHeader(target);
        target.Frame.Style = Selected == null ? null : StyleFor("Card");
        target.Loading.Visibility = Visibility.Collapsed;
        if (Selected is not { } path)
        {
            var prompt = target == hex
                ? RustyUi.Empty("\uE943", "Choose a file to inspect", "Open or drop a local file to read the first 128 KiB as hexadecimal and ASCII.")
                : RustyUi.Empty("\uE890", "Drop files or folders here", "Choose local files with Ctrl+O or drop up to 256 items here. Preview images, PDFs, media, archives, tables and text without launching another app.");
            var actions = RustyUi.Toolbar(ActionButton("Choose files", PickFiles, true));
            if (target == normal)
            {
                actions.Children.Add(ActionButton("Explorer shortcut", () => { GoTo(4); return Task.CompletedTask; }));
            }
            target.Body.Content = new ScrollViewer
            {
                Content = Stack(-1, prompt, actions), VerticalAlignment = VerticalAlignment.Center, MaxWidth = 520
            };
            return;
        }
        target.Status.Text = "Preparing preview…";
        target.Loading.Visibility = Visibility.Visible;
        try
        {
            JsonElement data;
            await previewGate.WaitAsync();
            try
            {
                if (generation != request || hostClosing) return;
                data = await CallAsync(new { op = target == hex ? "hex" : "load", path });
                if (generation != request)
                {
                    if (!hostClosing && data.GetProperty("kind").GetString() is "pdf" or "media")
                        await CallAsync(new { op = "release", revision = data.GetProperty("revision").GetInt64() });
                    return;
                }
            }
            finally { previewGate.Release(); }
            revision = data.GetProperty("revision").GetInt64();
            target.Status.Text = $"{data.GetProperty("summary")}  ·  {data.GetProperty("size")}" +
                (data.GetProperty("limited").GetBoolean() ? "  ·  Partial preview" : "");
            switch (data.GetProperty("kind").GetString())
            {
                case "rows":
                    canFilter = true;
                    target.HexRows = target == hex || data.GetProperty("summary").GetString() == "Binary · Hexadecimal";
                    RenderRows(data.GetProperty("view"));
                    break;
                case "image":
                    using (var stream = new InMemoryRandomAccessStream())
                    using (var writer = new DataWriter(stream))
                    {
                        writer.WriteBytes(Convert.FromBase64String(data.GetProperty("png").GetString()!));
                        await writer.StoreAsync();
                        writer.DetachStream();
                        await Picture(stream, request);
                    }
                    break;
                case "pdf":
                case "media":
                    await Native(path, data.GetProperty("kind").GetString() == "pdf", revision, request);
                    break;
            }
            if (generation == request) lastPreview = (path, target.Status.Text);
        }
        catch (Exception error)
        {
            if (generation != request) return;
            lastPreview = null;
            target.Frame.Style = null;
            target.Status.Text = "Reload with F5 or choose another item.";
            var panel = new StackPanel { Spacing = 12, Children = { RustyUi.Empty("\uE7BA", "Preview unavailable", error.Message) } };
            if (target != hex) panel.Children.Add(ActionButton("Try hex view", () => { GoTo(2); return Task.CompletedTask; }));
            target.Body.Content = new ScrollViewer { Content = panel };
        }
        finally { if (generation == request) target.Loading.Visibility = Visibility.Collapsed; }
    }

    partial void OnPreviewClosed()
    {
        shortcutTimer.Stop();
        StopViewer();
    }
}
