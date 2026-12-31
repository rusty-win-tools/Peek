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
        public readonly TextBlock Name = Heading("Drop files or folders here");
        public readonly TextBlock Status = Caption("Choose up to 256 local items. Files stay on this computer.");
        public readonly TextBlock Counter = Caption("");
        public readonly Button Back = IconButton("\uE76B", "Previous file"), Forward = IconButton("\uE76C", "Next file");
        public readonly TextBox Filter = new() { PlaceholderText = "Filter lines or rows", MaxLength = 240, Width = 200 };
        public readonly TextBlock Matches = Caption("");
        public readonly Button PreviousRows = IconButton("\uE76B", "Previous rows"), NextRows = IconButton("\uE76C", "More rows");
        public readonly StackPanel RowBar = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
        public int RowPage;
        public readonly ContentControl Tools = new();
        public readonly ContentControl Body = new()
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
        };
        public readonly ProgressBar Loading = new() { IsIndeterminate = true, Visibility = Visibility.Collapsed };
    }

    private readonly Surface normal = new(), hex = new(), info = new();
    private Surface ActiveSurface => hostIndex == 2 ? hex : normal;
    private readonly ListView queue = new();
    private readonly TextBlock details = Text("");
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
        return Row(target.Back, target.Name, Strip(target.Counter, target.Forward, reload));
    }

    private Grid Viewer(Surface target)
    {
        AutomationProperties.SetName(target.Filter, "Filter preview rows");
        target.RowBar.Children.Add(target.Filter);
        target.RowBar.Children.Add(target.PreviousRows);
        target.RowBar.Children.Add(target.Matches);
        target.RowBar.Children.Add(target.NextRows);
        target.PreviousRows.Click += async (_, _) => await GuardAsync(() => ReadPage(target.RowPage - 1));
        target.NextRows.Click += async (_, _) => await GuardAsync(() => ReadPage(target.RowPage + 1));
        target.Filter.TextChanged += (_, _) =>
        {
            if (!canFilter) return;
            viewRequest++;
            debounce.Stop();
            debounce.Start();
        };
        return Stack(4, Header(target), target.Status, target.Tools, target.Loading, Card(target.Body));
    }

    private void BuildPages()
    {
        ReceivePathsAsync = inputs => Open(inputs, hostIndex == 3, hostIndex == 2, true);
        AddPage("Preview", "\uE890", Viewer(normal), Load, Strip(ActionButton("Open files", PickFiles, true), ActionButton("Open folder", PickFolder)));
        AddPage("Details", "\uE946", Stack(1, Header(info), Card(new ScrollViewer { Content = details })), LoadDetails, Strip(
            ActionButton("Copy path", CopyPath), ActionButton("Show in Explorer", () => Reveal(Selected))));
        AddPage("Hex view", "\uE943", Viewer(hex), Load, ActionButton("Open files", PickFiles));
        AutomationProperties.SetName(queue, "Preview queue");
        queue.DoubleTapped += (_, _) => Choose(queue.SelectedIndex);
        queue.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) { e.Handled = true; Choose(queue.SelectedIndex); } };
        var queueGrid = Stack(1, queueHint, Card(queue), Strip(
            ActionButton("Preview", () => { Choose(queue.SelectedIndex); return Task.CompletedTask; }, true),
            ActionButton("Show in Explorer", () => Reveal(queue.SelectedIndex < 0 ? null : paths[queue.SelectedIndex])),
            ActionButton("Remove", Remove), ActionButton("Clear queue", ClearQueue)));
        AddPage("Queue", "\uE8FD", queueGrid, ShowQueue, Strip(ActionButton("Add files", PickFiles), ActionButton("Add folder", PickFolder)));
        var quick = new StackPanel { Spacing = 16, Children =
        {
            Heading("Quick look from Explorer"), shortcut,
            Text("Enable while Peek is running, select files in the foreground File Explorer tab and press Ctrl+Alt+Space. This replaces the in-memory queue. Nothing is registered on startup."),
            Heading("Navigate"), Text("Ctrl+O  ·  Choose files\nF5  ·  Reload\nLeft / Right  ·  Switch files\nPage Up / Down  ·  PDF pages\nCtrl+F  ·  Filter text and tables\nSpace  ·  Play or pause media\nEsc  ·  Pause and minimize"),
            Heading("Read-only previews"), Text("Inspect text, images, PDFs, audio, video, spreadsheets, documents, archives and folders without launching their associated apps. Office content is read without running macros. Archive entries are never extracted."),
            Heading("Limits"), Text("Select up to 256 local items. Text stops at 2 MiB or 50,000 lines. Tables and folders show up to 5,000 entries. Raster images are limited to 96 MiB and 32 MP, SVG to 4 MiB and document XML to 8 MiB. For unsupported or oversized formats open the file in Hex view to inspect the first 128 KiB."),
        } };
        AddPage("Quick look", "\uE897", Card(new ScrollViewer { Content = quick }), LeaveViewer);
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
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);
            var row = new ListViewItem { Content = new StackPanel { Padding = new Thickness(4, 8, 4, 8), Children =
            {
                Label(name.Length == 0 ? path : name), Caption(path)
            } } };
            AutomationProperties.SetName(row, path);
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
        queueHint.Text = paths.Count == 0 ? "Add or drop local files or folders." : $"{paths.Count} items · Double-click to preview · Stored in memory only";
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
        details.Text = "";
        normal.Name.Text = hex.Name.Text = "Drop files or folders here";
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
        details.Text = "Select a file or folder from the queue.";
        if (Selected is not { } path) return;
        int request = generation;
        var item = await CallAsync(new { op = "info", path });
        if (request != generation) return;
        var kind = item.GetProperty("folder").GetBoolean() ? "Folder" : "File";
        var preview = lastPreview is { } last && last.Path == path ? $"\nLast preview   {last.Summary}" : "";
        details.Text = $"{path}\n\n{kind}{preview}\n" +
            $"{item.GetProperty("size")}  ·  {item.GetProperty("bytes").GetInt64():N0} bytes\n\n" +
            $"Modified   {item.GetProperty("modified")}\nCreated   {item.GetProperty("created")}\n" +
            $"Read-only   {(item.GetProperty("readonly").GetBoolean() ? "Yes" : "No")}";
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
        target.Back.IsEnabled = index > 0;
        target.Forward.IsEnabled = index + 1 < paths.Count;
        target.Counter.Text = paths.Count > 0 ? $"{index + 1} / {paths.Count}" : "";
        string name = Path.GetFileName(Selected) ?? "";
        target.Name.Text = name.Length == 0 ? Selected ?? "Drop files or folders here" : name;
        ToolTipService.SetToolTip(target.Name, Selected);
    }

    private async Task Load()
    {
        StopViewer();
        var target = ActiveSurface;
        int request = generation;
        target.Filter.Text = "";
        UpdateHeader(target);
        target.Loading.Visibility = Visibility.Collapsed;
        if (Selected is not { } path)
        {
            target.Name.Text = "Drop files or folders here";
            target.Status.Text = "Use Ctrl+O to choose files. Enable the Explorer shortcut in Quick look.";
            target.Body.Content = new StackPanel
            {
                Spacing = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Children = { new FontIcon { Glyph = "\uE890", FontSize = 48 }, Heading("Preview without launching"),
                    Caption("Images, PDF, documents, media, archives and text"), ActionButton("Choose files", PickFiles, true) }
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
            target.Status.Text = "Cannot preview this item.";
            var panel = new StackPanel { Spacing = 12, Children = { Text(error.Message) } };
            if (target != hex) panel.Children.Add(ActionButton("Try hex view", () => { GoTo(2); return Task.CompletedTask; }));
            target.Body.Content = panel;
        }
        finally { if (generation == request) target.Loading.Visibility = Visibility.Collapsed; }
    }

    partial void OnPreviewClosed()
    {
        shortcutTimer.Stop();
        StopViewer();
    }
}
