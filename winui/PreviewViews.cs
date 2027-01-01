using System.Globalization;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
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
        target.LineOptions.Content = null;
        target.RowPage = data.GetProperty("page").GetInt32();
        int pages = data.GetProperty("pages").GetInt32();
        int count = data.GetProperty("count").GetInt32();
        var columns = data.GetProperty("columns").EnumerateArray().Select(v => v.GetString()!).ToArray();
        string unit = columns.Length == 0 && !target.HexRows ? "lines" : "rows";
        target.PreviousRows.IsEnabled = target.RowPage > 0;
        target.NextRows.IsEnabled = target.RowPage + 1 < pages;
        target.PreviousRows.Visibility = target.NextRows.Visibility = ShowIf(pages > 1);
        target.Matches.Text = (pages > 1 ? $"Page {target.RowPage + 1:N0} / {pages:N0}   ·   " : "") + $"{count:N0} {unit}";
        target.Frame.Style = count > 0 ? StyleFor("Card") : null;
        if (count == 0)
        {
            target.Body.Content = target.Filter.Text.Length == 0
                ? RustyUi.Empty("\uE8A5", "Nothing to display", "This item has no preview rows. Use Details to inspect its properties.")
                : RustyUi.Empty("\uE721", "No matching lines or rows", "Shorten or clear the filter to see more of the preview.");
            return;
        }
        var rows = data.GetProperty("rows").EnumerateArray().ToArray();
        target.Body.Content = columns.Length == 0 ? Lines(target, rows) : Table(columns, rows);
    }

    private static ScrollViewer Lines(Surface target, JsonElement[] rows)
    {
        var panel = new StackPanel { Spacing = 2 };
        var scroll = new ScrollViewer { Content = panel };
        var font = new FontFamily("Consolas");
        var lines = new List<TextBlock>(rows.Length);
        void Add(string number, TextBlock value)
        {
            var index = RustyUi.Cell(number, numeric: true, muted: true);
            index.VerticalAlignment = VerticalAlignment.Top;
            value.FontFamily = font;
            value.FontSize = 13;
            var row = RustyUi.Cells((index, 1), (value, 1));
            row.ColumnDefinitions[0].Width = new GridLength(44);
            panel.Children.Add(row);
        }
        if (target.HexRows)
        {
            var ruler = Caption("Offset     " + string.Join(" ", Enumerable.Range(0, 16).Select(i => $"{i:X2}")) + "   ASCII");
            ruler.Margin = new Thickness(0, 0, 0, 6);
            Add("#", ruler);
        }
        foreach (var row in rows)
        {
            var cells = row.GetProperty("cells");
            var line = Text(cells.GetArrayLength() == 0 ? "" : cells[0].GetString()!);
            lines.Add(line);
            Add(row.GetProperty("number").ToString(), line);
        }
        void Wrap(bool enabled)
        {
            foreach (var line in lines) line.TextWrapping = enabled ? TextWrapping.Wrap : TextWrapping.NoWrap;
            scroll.HorizontalScrollMode = enabled ? ScrollMode.Disabled : ScrollMode.Enabled;
            scroll.HorizontalScrollBarVisibility = enabled ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        }
        Wrap(!target.HexRows && target.WrapLines);
        if (!target.HexRows)
        {
            var wrap = new CheckBox { Content = "Wrap lines", MinWidth = 0, IsChecked = target.WrapLines };
            wrap.Click += (_, _) => Wrap(target.WrapLines = wrap.IsChecked == true);
            target.LineOptions.Content = wrap;
        }
        AutomationProperties.SetName(scroll, target.HexRows ? "Hexadecimal and ASCII preview" : "Text preview");
        return scroll;
    }

    private ScrollViewer Table(string[] columns, JsonElement[] rows)
    {
        var records = rows.Select(row => (
            Number: row.GetProperty("number").ToString(),
            Values: row.GetProperty("cells").EnumerateArray().Select(cell => cell.GetString()!).ToArray(),
            Path: row.GetProperty("path").GetString())).ToArray();
        bool folder = records.Any(row => row.Path != null);
        bool IsNumber(int i)
        {
            if (columns[i] is "Size" or "Packed") return true;
            bool found = false;
            foreach (var row in records)
            {
                if (i >= row.Values.Length || string.IsNullOrWhiteSpace(row.Values[i])) continue;
                if (!double.TryParse(row.Values[i], NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out _))
                    return false;
                found = true;
            }
            return found;
        }
        var numeric = Enumerable.Range(0, columns.Length).Select(IsNumber).ToArray();
        var weights = columns.Select((label, i) => i == 0 && (folder || label == "Entry") ? 2.7 :
            numeric[i] || folder ? 1 : 1.55).ToArray();

        Grid Line(string number, string[] values, string? child, bool header = false)
        {
            var cells = new List<(FrameworkElement, double)> { (RustyUi.Cell(number, numeric: true, muted: true), 1) };
            for (int i = 0; i < columns.Length; i++)
            {
                var value = RustyUi.Cell(i < values.Length ? values[i] : "", numeric[i], muted: header);
                value.IsTextSelectionEnabled = !header;
                cells.Add((value, weights[i]));
            }
            if (folder)
            {
                FrameworkElement action = new Grid();
                if (child != null)
                {
                    var browse = ActionButton("Preview", () => OpenChild(child));
                    browse.Style = StyleFor("SubtleButtonStyle");
                    AutomationProperties.SetName(browse, $"Preview {Path.GetFileName(child)}");
                    ToolTipService.SetToolTip(browse, child);
                    action = browse;
                }
                cells.Add((action, 1));
            }
            var line = RustyUi.Cells(cells.ToArray());
            line.Padding = new Thickness(6, 5, 12, 5);
            line.ColumnDefinitions[0].Width = new GridLength(44);
            if (folder) line.ColumnDefinitions[^1].Width = new GridLength(84);
            return line;
        }
        var heading = RustyUi.Inset(Line("#", columns, null, true));
        heading.Padding = new Thickness(0);
        var panel = new StackPanel();
        foreach (var row in records) panel.Children.Add(Line(row.Number, row.Values, row.Path));
        var body = new ScrollViewer { Content = panel };
        AutomationProperties.SetName(body, folder ? "Folder entries" : "Table rows");
        var table = Stack(1, heading, body);
        double minimum = 62 + columns.Length * 12 + weights.Sum() * 90 + (folder ? 96 : 0);
        table.Width = minimum;
        var scroll = new ScrollViewer
        {
            HorizontalScrollMode = ScrollMode.Enabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = table
        };
        scroll.SizeChanged += (_, e) => table.Width = Math.Max(minimum, e.NewSize.Width);
        return scroll;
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
        AutomationProperties.SetName(video, file.Name);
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
        AutomationProperties.SetName(image, pdf == null ? normal.Name.Text : $"{normal.Name.Text}, page {pdfPage + 1} of {pdf.PageCount}");
        var scroll = new ScrollViewer
        {
            Content = image, ZoomMode = ZoomMode.Enabled, MinZoomFactor = 0.01f, MaxZoomFactor = 8f,
            HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        };
        var scale = RustyUi.Cell("", numeric: true, muted: true);
        scale.MinWidth = 46;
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
        var smaller = IconButton("\uE71F", "Zoom out");
        var bigger = IconButton("\uE8A3", "Zoom in");
        smaller.Click += (_, _) => Zoom(scroll.ZoomFactor / 1.25);
        bigger.Click += (_, _) => Zoom(scroll.ZoomFactor * 1.25);
        var tools = RustyUi.Toolbar(ActionButton("Fit", () => { Zoom(null); return Task.CompletedTask; }),
            ActionButton("100%", () => { Zoom(1.0 / Root.XamlRoot.RasterizationScale); return Task.CompletedTask; }),
            Strip(smaller, scale, bigger));
        if (pdf != null)
        {
            var prev = IconButton("\uE76B", "Previous PDF page");
            var next = IconButton("\uE76C", "Next PDF page");
            prev.IsEnabled = pdfPage > 0;
            next.IsEnabled = pdfPage + 1 < pdf.PageCount;
            prev.Click += async (_, _) => await GuardAsync(() => RenderPdf((int)pdfPage - 1));
            next.Click += async (_, _) => await GuardAsync(() => RenderPdf((int)pdfPage + 1));
            var input = new NumberBox { Width = 95, Minimum = 1, Maximum = pdf.PageCount, Value = pdfPage + 1 };
            AutomationProperties.SetName(input, "PDF page");
            input.ValueChanged += async (_, e) =>
            {
                if (!double.IsNaN(e.NewValue)) await GuardAsync(() => RenderPdf((int)e.NewValue - 1));
            };
            tools.Children.Add(Strip(prev, input, RustyUi.Cell($"of {pdf.PageCount:N0}", muted: true), next));
        }
        normal.Body.Content = scroll;
        normal.Tools.Content = tools;
    }
}
