using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Streams;

namespace RustyPreview;

public sealed partial class MainWindow
{
    private double? manualZoom;

    private async Task ReadPage(int page)
    {
        if (!canFilter) return;
        int request = ++viewRequest;
        var data = await CallAsync(new { op = "page", page, revision, filter = ActiveSurface.Filter.Text });
        if (request == viewRequest) RenderRows(data);
    }

    private void RenderRows(JsonElement data)
    {
        var target = ActiveSurface;
        target.Tools.Content = target.RowBar;
        target.RowPage = data.GetProperty("page").GetInt32();
        int pages = data.GetProperty("pages").GetInt32();
        int count = data.GetProperty("count").GetInt32();
        target.PreviousRows.IsEnabled = target.RowPage > 0;
        target.NextRows.IsEnabled = target.RowPage + 1 < pages;
        target.Matches.Text = $"{target.RowPage + 1} / {pages} · {count:N0} rows";
        if (count == 0)
        {
            target.Body.Content = Text(target.Filter.Text.Length == 0 ? "Empty preview." : "No matching lines or rows.");
            return;
        }
        var columns = data.GetProperty("columns").EnumerateArray().Select(v => v.GetString()!).ToArray();
        var panel = new StackPanel { Spacing = columns.Length == 0 ? 2 : 8 };
        if (columns.Length != 0)
        {
            var header = Strip(Caption("#"));
            ((TextBlock)header.Children[0]).Width = 54;
            foreach (string column in columns)
            {
                var name = Label(column);
                name.Width = 190;
                ToolTipService.SetToolTip(name, column);
                header.Children.Add(name);
            }
            panel.Children.Add(header);
        }
        foreach (var row in data.GetProperty("rows").EnumerateArray())
        {
            var number = Caption(row.GetProperty("number").ToString());
            number.Width = 54;
            var cells = Strip(number);
            foreach (var cell in row.GetProperty("cells").EnumerateArray())
            {
                var block = Text(cell.GetString()!);
                block.TextWrapping = TextWrapping.NoWrap;
                if (columns.Length == 0) block.FontFamily = new FontFamily("Consolas");
                else
                {
                    block.Width = 190;
                    block.TextTrimming = TextTrimming.CharacterEllipsis;
                    ToolTipService.SetToolTip(block, block.Text);
                }
                cells.Children.Add(block);
            }
            if (row.GetProperty("path").GetString() is { } child)
            {
                var browse = ActionButton("Preview", () => OpenChild(child));
                cells.Children.Add(browse);
            }
            panel.Children.Add(cells);
        }
        target.Body.Content = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = panel
        };
    }

    private async Task Native(string path, bool document, long fileRevision, int request)
    {
        StorageFile file;
        IRandomAccessStream? stream = null;
        try
        {
            file = await StorageFile.GetFileFromPathAsync(path);
            if (generation != request || hostClosing) return;
            stream = await file.OpenAsync(FileAccessMode.Read);
        }
        finally
        {
            if (!hostClosing)
            {
                try { await CallAsync(new { op = "release", revision = fileRevision }); }
                catch { stream?.Dispose(); throw; }
            }
        }
        if (generation != request || hostClosing) { stream.Dispose(); return; }
        opened = stream;
        if (document)
        {
            var loaded = await PdfDocument.LoadFromStreamAsync(stream);
            if (generation != request) return;
            if (loaded.PageCount == 0) throw new InvalidOperationException("This PDF has no pages.");
            pdf = loaded;
            normal.Status.Text = $"PDF · {loaded.PageCount} pages · {stream.Size:N0} bytes";
            await RenderPdf(0);
            return;
        }
        var video = new MediaPlayerElement { AreTransportControlsEnabled = true, AutoPlay = false };
        source = MediaSource.CreateFromStream(stream, file.ContentType);
        player = new MediaPlayer { AutoPlay = false };
        player.MediaFailed += (_, args) =>
        {
            string message = args.ErrorMessage;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (generation == request) Notify($"Windows could not decode this media: {message}", InfoBarSeverity.Error);
            });
        };
        video.SetMediaPlayer(player);
        normal.Body.Content = video;
        player.Source = source;
    }

    private async Task RenderPdf(int number)
    {
        if (pdf == null || rendering || number < 0 || number >= pdf.PageCount) return;
        int request = generation;
        rendering = true;
        normal.Loading.Visibility = Visibility.Visible;
        try
        {
            using var page = pdf.GetPage((uint)number);
            var size = page.Size;
            if (!double.IsFinite(size.Width) || !double.IsFinite(size.Height) || size.Width <= 0 || size.Height <= 0)
                throw new InvalidOperationException("Invalid PDF page dimensions.");
            double scale = 2200.0 / Math.Max(size.Width, size.Height);
            var options = new PdfPageRenderOptions
            {
                DestinationWidth = (uint)Math.Max(1, Math.Round(size.Width * scale)),
                DestinationHeight = (uint)Math.Max(1, Math.Round(size.Height * scale))
            };
            using var stream = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(stream, options);
            if (generation != request) return;
            if (stream.Size is 0 or > 33554432) throw new InvalidOperationException("Rendered page exceeds the display limit.");
            pdfPage = (uint)number;
            await Picture(stream, request);
        }
        finally
        {
            if (generation == request)
            {
                rendering = false;
                normal.Loading.Visibility = Visibility.Collapsed;
            }
        }
    }

    private async Task Picture(IRandomAccessStream stream, int request)
    {
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        if (generation != request) return;
        var image = new Image { Source = bitmap, Width = bitmap.PixelWidth, Height = bitmap.PixelHeight, Stretch = Stretch.Uniform };
        var scroll = new ScrollViewer
        {
            Content = image, ZoomMode = ZoomMode.Enabled, MinZoomFactor = 0.01f, MaxZoomFactor = 8f,
            HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        };
        var scale = Caption("");
        float requestedZoom = 1;
        void Zoom(double? factor)
        {
            if (generation != request || scroll.ActualWidth <= 0 || scroll.ActualHeight <= 0) return;
            manualZoom = factor;
            double dpi = Root.XamlRoot.RasterizationScale;
            double fit = Math.Min(1.5 / dpi, Math.Min(scroll.ActualWidth / image.Width, scroll.ActualHeight / image.Height));
            requestedZoom = (float)Math.Clamp(factor ?? fit, 0.01, 8.0);
            scale.Text = $"{requestedZoom * dpi:P0}";
            scroll.ChangeView(null, null, requestedZoom, true);
        }
        scroll.Loaded += (_, _) => Zoom(manualZoom);
        scroll.SizeChanged += (_, _) => { if (manualZoom == null) Zoom(null); };
        scroll.ViewChanged += (_, args) =>
        {
            if (args.IsIntermediate || generation != request || Math.Abs(scroll.ZoomFactor - requestedZoom) < 0.001) return;
            manualZoom = requestedZoom = scroll.ZoomFactor;
            scale.Text = $"{requestedZoom * Root.XamlRoot.RasterizationScale:P0}";
        };
        var tools = Strip(ActionButton("Fit", () => { Zoom(null); return Task.CompletedTask; }),
            ActionButton("100%", () => { Zoom(1.0 / Root.XamlRoot.RasterizationScale); return Task.CompletedTask; }));
        var smaller = IconButton("\uE71F", "Zoom out");
        var bigger = IconButton("\uE8A3", "Zoom in");
        smaller.Click += (_, _) => Zoom(scroll.ZoomFactor / 1.25);
        bigger.Click += (_, _) => Zoom(scroll.ZoomFactor * 1.25);
        tools.Children.Add(smaller);
        tools.Children.Add(bigger);
        tools.Children.Add(scale);
        if (pdf != null)
        {
            var prev = IconButton("\uE76B", "Previous PDF page");
            var next = IconButton("\uE76C", "Next PDF page");
            prev.IsEnabled = pdfPage > 0;
            next.IsEnabled = pdfPage + 1 < pdf.PageCount;
            prev.Click += async (_, _) => await GuardAsync(() => RenderPdf((int)pdfPage - 1));
            next.Click += async (_, _) => await GuardAsync(() => RenderPdf((int)pdfPage + 1));
            var input = new NumberBox { Width = 95, Minimum = 1, Maximum = pdf.PageCount, Value = pdfPage + 1 };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(input, "PDF page");
            input.ValueChanged += async (_, e) =>
            {
                if (!double.IsNaN(e.NewValue)) await GuardAsync(() => RenderPdf((int)e.NewValue - 1));
            };
            tools.Children.Add(prev);
            tools.Children.Add(input);
            tools.Children.Add(Caption($"of {pdf.PageCount}"));
            tools.Children.Add(next);
        }
        normal.Body.Content = scroll;
        normal.Tools.Content = tools;
    }
}
