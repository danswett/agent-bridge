using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using AgentBridge.App.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;

namespace AgentBridge.App;

public sealed partial class SentMessageView : StackPanel
{
    public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(
        nameof(Message), typeof(string), typeof(SentMessageView), new PropertyMetadata("", (d, _) => ((SentMessageView)d).Draw()));
    public string Message { get => (string)GetValue(MessageProperty); set => SetValue(MessageProperty, value); }
    // The card the bubble is drawn for (Copilot on #8690): SessionsPage reuses one SessionView, so a new card
    // with the same message text still redraws, and nothing asked for the old card's host fills the new one.
    public static readonly DependencyProperty OwnerProperty = DependencyProperty.Register(
        nameof(Owner), typeof(object), typeof(SentMessageView), new PropertyMetadata(null, (d, e) =>
        {
            if (e.OldValue != e.NewValue) { var view = (SentMessageView)d; view.shown = null; view.Draw(); }
        }));
    public object? Owner { get => GetValue(OwnerProperty); set => SetValue(OwnerProperty, value); }
    public bool Reading { get; set; } = true;
    int generation;
    string? shown;
    // Images still to decode, and what their last decode added: drawn once the view is loaded.
    List<Attachment> decode = [];
    StackPanel? attachments;
    readonly List<UIElement> decoded = [];
    bool drawnImages = true;
    // Boxes drawn while the host could not be asked (#8392), asked once it can; waited for only while loaded.
    Action? askLater;
    IDisposable? hostWait;

    [GeneratedRegex(@"^@((?:[a-z]:[\\/]|/|\\\\)[^\s]*[\\/]attachments[\\/][0-9a-f]{32}-([0-9a-z._-]+))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Reference();

    sealed record Attachment(string Path, string Name, bool Image, string? Cached = null)
    {
        // A thumbnail this device kept when it sent the image, read when the file itself is not here.
        public string Source => Cached ?? Path;
    }
    sealed record Picture(Attachment File, long Bytes, uint Width, uint Height, BitmapImage Thumbnail);

    public SentMessageView()
    {
        Spacing = 8;
        // MITIGATION (#7529): Loaded is raised within the layout tick. Rebuilding the bubble there, after
        // Unloaded had emptied it, changed its height in that pass; in a virtualised history the change
        // realised and recycled rows again, and the pass could never settle (LayoutCycleException). What is
        // known without reading a file is drawn with the message; Loaded only starts decoding images,
        // whose boxes are sized from their headers a turn later, and Unloaded only stops that.
        Loaded += (_, _) => { DrawImages(); WaitForHost(); };
        Unloaded += (_, _) => { if (!drawnImages) { generation++; } hostWait?.Dispose(); hostWait = null; };
    }

    void WaitForHost()
    {
        // Only while loaded (Copilot on #8687): a recycled, unloaded view must not ask for an old card's images; Loaded asks again.
        if (!IsLoaded || askLater is null || hostWait is not null || Card() is not { } card) { return; }
        var wait = card.WhenThumbnailsAskable(() => { hostWait?.Dispose(); hostWait = null; var ask = askLater; askLater = null; ask?.Invoke(); });
        // Run at once, it has nothing left to wait for.
        if (askLater is not null) { hostWait = wait; }
    }

    void Draw()
    {
        // Text must take part in the header's first measure, before the conversation is pinned.
        if (shown == Message) { return; }
        shown = Message;
        generation++;
        askLater = null;
        hostWait?.Dispose();
        hostWait = null;
        Children.Clear();
        var files = new List<Attachment>();
        var parts = Regex.Split(Message ?? "", @"(\s+)");
        var pasted = 0;
        for (var i = 0; i < parts.Length; i += 2)
        {
            var match = Reference().Match(parts[i]);
            if (!match.Success) { continue; }
            var name = match.Groups[2].Value;
            var image = Path.GetExtension(name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" or ".tif" or ".tiff";
            if (image && name.StartsWith("pasted.", StringComparison.OrdinalIgnoreCase)) { name = $"Pasted image{(++pasted > 1 ? $" {pasted}" : "")}"; }
            var path = match.Groups[1].Value;
            files.Add(new(path, name, image, image && !Here(path) ? SentThumbnails.Find(path) : null));
            parts[i] = "";
            if (i + 1 < parts.Length) { parts[i + 1] = ""; }
        }
        attachments = files.Count > 0 ? new StackPanel { Spacing = 4 } : null;
        if (attachments is not null) { Children.Add(attachments); }
        decoded.Clear();
        // Every image has a box from the start: from this device, its kept copy, or the host, a later turn.
        decode = [.. files.Where(f => f.Image)];
        var chips = files.Where(f => !decode.Contains(f)).ToList();
        if (chips.Count > 0) { AppLog.Write($"sent files shown as chips: {chips.Count}"); }
        if (attachments is not null) { AddChips(attachments, chips, null); }
        // The images' boxes, at the sizes their pictures will have, so decoding never changes the bubble's height.
        if (attachments is not null && decode.Count > 0) { var boxes = Boxes(decode.Count); attachments.Children.Insert(0, boxes); decoded.Add(boxes); }
        drawnImages = decode.Count == 0;
        var text = files.Count > 0 ? string.Concat(parts).Trim() : Message;
        if (!string.IsNullOrEmpty(text))
        {
            Children.Add(new TextBlock
            {
                Text = text, Style = (Style)Application.Current.Resources[Reading ? "AbTypeReading" : "AbTypeRow"],
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Margin = new Thickness(8, 2, 8, 2),
            });
        }
        if (IsLoaded) { DrawImages(); }
    }

    void DrawImages()
    {
        if (drawnImages || attachments is null) { return; }
        _ = DrawAttachments(decode, attachments, ++generation);
    }

    // The card of the session this bubble is in, which asks its host for what this device lacks.
    SessionCardViewModel? Card()
    {
        for (DependencyObject? at = this; at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (at is SessionView { Card: { } card }) { return card; }
        }
        return null;
    }

    static bool Here(string path)
    {
        try { return Local(path) && File.Exists(path); }
        catch (Exception e) when (Unavailable(e)) { return false; }
    }

    static (double Width, double Height) BoxSize(int count) => count == 1 ? (240, 160) : (116, 116);

    static Grid Layout(int count)
    {
        var grid = new Grid { ColumnSpacing = 4, RowSpacing = 4, HorizontalAlignment = HorizontalAlignment.Left };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (count > 1) { grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); }
        for (var i = 0; i < Math.Min(count, 4); i += 2) { grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); }
        return grid;
    }

    static Grid Boxes(int count)
    {
        var grid = Layout(count);
        var (width, height) = BoxSize(count);
        for (var i = 0; i < Math.Min(count, 4); i++)
        {
            var box = new Border { Width = width, Height = height, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = Ui.Brush("AbStroke") };
            Grid.SetRow(box, i / 2);
            Grid.SetColumn(box, i % 2);
            grid.Children.Add(box);
        }
        return grid;
    }

    static void AddChips(StackPanel panel, List<Attachment> chips, List<UIElement>? added)
    {
        var made = new List<UIElement>();
        foreach (var file in chips.Take(3)) { made.Add(Chip(file)); }
        if (chips.Count > 3)
        {
            var all = new StackPanel { Spacing = 4 };
            foreach (var file in chips.Skip(3)) { all.Children.Add(Chip(file)); }
            made.Add(new Button { Content = $"+{chips.Count - 3} more files", MinHeight = 44, Flyout = new Flyout { Content = new ScrollViewer { Content = all, MaxHeight = 400 } } });
        }
        foreach (var element in made) { panel.Children.Add(element); }
        added?.AddRange(made);
    }

    static bool Local(string path) => path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':'
        && new DriveInfo(path[..3]).DriveType is DriveType.Fixed or DriveType.Removable;
    static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException or COMException or ArgumentException or NotSupportedException;
    static string Size(long bytes) => bytes < 1024 ? $"{bytes} B" : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes / (1024.0 * 1024):0.#} MB";

    static async Task<Picture?> Read(Attachment file)
    {
        if (!file.Image) { return null; }
        try
        {
            // Never probe UNC paths or mapped network drives, even if a remote host mentioned one.
            if (file.Cached is null && !Local(file.Path)) { return null; }
            using var input = File.OpenRead(file.Source);
            if (input.Length > 32 * 1024 * 1024) { return null; }
            using var stream = input.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > 16_000_000) { return null; }
            var scale = Math.Min(1, 240.0 / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            var bitmap = new BitmapImage { DecodePixelWidth = Math.Max(1, (int)(decoder.PixelWidth * scale)), DecodePixelHeight = Math.Max(1, (int)(decoder.PixelHeight * scale)) };
            return new(file, input.Length, decoder.PixelWidth, decoder.PixelHeight, bitmap);
        }
        catch (Exception e) when (Unavailable(e))
        {
            AppLog.Write($"sent image unavailable: {e.GetType().Name}");
            return null;
        }
    }

    static Border Chip(Attachment file, string note = "Not available on this device") => new()
    {
        CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = Ui.Brush("AbStroke"),
        Padding = new Thickness(8), MinHeight = 48, MaxWidth = 280, HorizontalAlignment = HorizontalAlignment.Left,
        Child = new TextBlock { Text = file.Name + (file.Image ? "\n" + note : ""), TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["AbTypeRow"] },
    };

    static Border Preview(Picture p, bool single, ProgressRing busy, double width, double height)
    {
        var image = new Image { Source = p.Thumbnail, Stretch = single ? Stretch.Uniform : Stretch.UniformToFill };
        // Alone, an image is never drawn larger than its pixels, inside the box's border.
        if (single)
        {
            var scale = Math.Min(1, Math.Min((width - 2) / Math.Max(1u, p.Width), (height - 2) / Math.Max(1u, p.Height)));
            image.Width = p.Width * scale;
            image.Height = p.Height * scale;
        }
        AutomationProperties.SetAutomationId(image, "SentImage");
        AutomationProperties.SetName(image, p.File.Name);
        return new Border { CornerRadius = new CornerRadius(8), Child = new Grid { Children = { image, busy } } };
    }

    static string Named(Picture p) =>
        p.File.Cached is not null ? $"Image, {p.File.Name}. Opens a smaller copy." : $"Image, {p.File.Name}, {Size(p.Bytes)}. Opens larger.";

    // An image from the host, checked, kept under its (host, ref) key and decoded; null and why not, otherwise.
    async Task<(Picture? Picture, string Note)> Fetched(Attachment file, Task<SentThumbnail> fetch, int version, SessionCardViewModel card)
    {
        var got = await fetch;
        if (got.State == SentThumbnailState.Busy)
        {
            // A busy host is asked once more, a little later, into the same box; not once the bubble has moved on.
            await Task.Delay(TimeSpan.FromSeconds(3));
            if (version != generation) { return (null, got.Note); }
            // Scrolled away meanwhile: asked once it is shown again, as Loaded no longer redraws a drawn bubble.
            if (!IsLoaded) { var back = new TaskCompletionSource(); void Shown(object s, RoutedEventArgs e) { Loaded -= Shown; back.TrySetResult(); } Loaded += Shown; await back.Task; }
            if (version == generation && card.AskThumbnail("@" + file.Path) is { } again) { got = await again; }
            if (version != generation) { return (null, got.Note); }
        }
        var kept = got is { State: SentThumbnailState.Ready, Bytes: { } bytes } ? await SentThumbnails.SaveBytesAsync(card.HostKey, file.Path, bytes) : null;
        if (got.State != SentThumbnailState.Ready) { AppLog.Write($"sent image from the host: {got.State}"); }
        var picture = kept is null || version != generation ? null : await Read(file with { Cached = kept });
        if (picture is null || version != generation) { return (null, got.Note); }
        try
        {
            using var input = File.OpenRead(kept!);
            using var stream = input.AsRandomAccessStream();
            await picture.Thumbnail.SetSourceAsync(stream);
            return (picture, got.Note);
        }
        catch (Exception e) when (Unavailable(e)) { return (null, got.Note); }
    }

    // An image from the host fills the box reserved for it, at the same size; otherwise the box says why not.
    async Task Fill(Attachment file, Task<SentThumbnail> fetch, Button button, Action shown, List<Picture> pictures, bool single, int version, SessionCardViewModel card)
    {
        var (picture, note) = await Fetched(file, fetch, version, card);
        if (version != generation) { return; }
        if (picture is null) { button.Content = Chip(file, note); button.IsEnabled = false; AutomationProperties.SetName(button, $"{file.Name}, {note}"); return; }
        pictures.Add(picture);
        button.Content = Preview(picture, single, new ProgressRing { IsActive = false, Visibility = Visibility.Collapsed }, button.Width, button.Height);
        button.Tag = picture;
        button.IsEnabled = true;
        AutomationProperties.SetName(button, Named(picture));
        shown();
    }

    async Task DrawAttachments(List<Attachment> files, StackPanel panel, int version)
    {
        // Never inside the layout tick that raised Loaded: what is added waits for a later turn.
        await Task.Yield();
        if (version != generation) { return; }
        var card = Card();
        var read = new List<(Attachment File, Picture? Picture)>();
        foreach (var listed in files)
        {
            // One this bubble's host made for this device before is read from disk, never another host's for the same path.
            var file = listed.Cached is null && card is not null && !Here(listed.Path) && SentThumbnails.Find(listed.Path, card.HostKey) is { } made
                ? listed with { Cached = made } : listed;
            var picture = await Read(file);
            if (version != generation) { return; }
            read.Add((file, picture));
        }
        // Every image keeps the box Draw reserved for it, decoded or not, so the bubble's height stays.
        var pictures = read.Where(r => r.Picture is not null).Select(r => r.Picture!).ToList();
        var grid = Layout(read.Count);
        var (width, height) = BoxSize(read.Count);
        var count = Math.Min(read.Count, 4);
        var previews = new List<(Picture Picture, Button Button, ProgressRing Busy)>();
        var fetches = new List<(Attachment File, Task<SentThumbnail> Fetch, Button Button)>();
        var unasked = new List<(Attachment File, Button Button)>();
        Button? moreButton = null;
        // One opening at a time (Copilot on #8687): a fill arriving meanwhile never re-enables the tile, and the
        // tile, once something shows, reads "+N" again even after an earlier opening found nothing.
        var opening = false;
        void Shown()
        {
            if (opening || moreButton is null || pictures.Count == 0) { return; }
            moreButton.Content = new TextBlock { Text = $"+{read.Count - 3}" };
            AutomationProperties.SetName(moreButton, $"{read.Count - 3} more images. Opens larger.");
            moreButton.IsEnabled = true;
        }
        // Those behind "+N more" are asked for only once the gallery opens, through the same per-host bound.
        var behind = read.Count > 4 && card is not null ? read.Skip(3).Where(r => r.Picture is null && r.File.Cached is null && !Here(r.File.Path)).Select(r => r.File).ToList() : [];
        async Task Behind(Attachment file, Task<SentThumbnail> fetch) { if (await Fetched(file, fetch, version, card!) is ({ } picture, _) && version == generation) { pictures.Add(picture); } }
        // It opens even when the first three show nothing (#8391), then waits for what is behind it.
        var tile = new SentMoreTile(behind.Select(file => (Func<Task?>)(() => card!.AskThumbnail("@" + file.Path) is { } fetch ? Behind(file, fetch) : null)));
        for (var i = 0; i < count; i++)
        {
            var (file, p) = read[i];
            var more = i == 3 && read.Count > 4;
            var busy = new ProgressRing { Width = 20, Height = 20, IsActive = false, Visibility = Visibility.Collapsed };
            var asks = !more && p is null && file.Cached is null && !Here(file.Path);
            var fetch = asks ? card?.AskThumbnail("@" + file.Path) : null;
            object content = more ? new TextBlock { Text = $"+{read.Count - 3}" }
                : p is not null ? Preview(p, read.Count == 1, busy, width, height)
                : fetch is null ? Chip(file)
                : new ProgressRing { Width = 20, Height = 20, IsActive = true };
            var button = new Button
            {
                Content = content, Width = width, Height = height, IsEnabled = more ? tile.CanOpen(pictures.Count) : pictures.Count > 0 && p is not null,
                Padding = new Thickness(0), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Tag = p,
            };
            if (more) { moreButton = button; }
            AutomationProperties.SetAutomationId(button, "SentAttachment");
            AutomationProperties.SetName(button, more ? $"{read.Count - 3} more images. Opens larger."
                : p is not null ? Named(p) : fetch is not null ? $"{file.Name}, loading" : $"{file.Name}, Not available on this device");
            button.Click += async (_, _) =>
            {
                if (opening) { return; }
                opening = true;
                try
                {
                    var before = pictures.Count;
                    // Refused by the tile before this box is touched while an earlier open waits; that open enlarges (#8693, #8718).
                    if (!await tile.ClickAsync(() => pictures.Count, enabled => button.IsEnabled = enabled)) { return; }
                    // Unloaded during the wait bumps generation only while images are undrawn, so a detached view is refused here
                    // too (Copilot on #8687): Enlarge reads XamlRoot.
                    if (version != generation || !IsLoaded || XamlRoot is null) { return; }
                    if (pictures.Count == 0)
                    {
                        button.Content = new TextBlock { Text = $"+{read.Count - 3}\nNot available", TextAlignment = TextAlignment.Center };
                        AutomationProperties.SetName(button, $"{read.Count - 3} more images, Not available on this device");
                        // Those not yet asked for (the host reconnecting) are asked for by the next opening.
                        button.IsEnabled = tile.CanOpen(0);
                        return;
                    }
                    button.IsEnabled = true;
                    await Enlarge(pictures, Math.Max(0, button.Tag is Picture held ? pictures.IndexOf(held) : Math.Min(Math.Min(3, before), pictures.Count - 1)));
                }
                finally
                {
                    opening = false;
                    if (version == generation) { Shown(); }
                }
            };
            Grid.SetRow(button, i / 2);
            Grid.SetColumn(button, i % 2);
            grid.Children.Add(button);
            if (p is not null && !more) { previews.Add((p, button, busy)); }
            if (fetch is not null) { fetches.Add((file, fetch, button)); }
            else if (asks && card is not null) { unasked.Add((file, button)); }
        }
        // The reserved boxes, or an earlier decode stopped by Unloaded, are replaced only now, by boxes of the same sizes.
        foreach (var element in decoded) { panel.Children.Remove(element); }
        decoded.Clear();
        panel.Children.Insert(0, grid);
        decoded.Add(grid);
        foreach (var (file, fetch, button) in fetches) { _ = Fill(file, fetch, button, Shown, pictures, read.Count == 1, version, card!); }
        // Drawn while the host reconnects: the same boxes are asked for once it can answer, the bubble unchanged (#8392).
        if (unasked.Count > 0)
        {
            askLater = () =>
            {
                if (version != generation) { return; }
                foreach (var (file, button) in unasked)
                {
                    if (card!.AskThumbnail("@" + file.Path) is not { } fetch) { continue; }
                    button.Content = new ProgressRing { Width = 20, Height = 20, IsActive = true };
                    AutomationProperties.SetName(button, $"{file.Name}, loading");
                    _ = Fill(file, fetch, button, Shown, pictures, read.Count == 1, version, card);
                }
            };
            WaitForHost();
        }
        // Reserve each box from its header before decoding pixels, so loading cannot reflow the bubble.
        foreach (var (picture, button, busy) in previews)
        {
            if (version != generation) { return; }
            try
            {
                using var input = File.OpenRead(picture.File.Source);
                if (input.Length > 32 * 1024 * 1024) { throw new IOException("Image exceeds the display limit."); }
                using var stream = input.AsRandomAccessStream();
                var loading = picture.Thumbnail.SetSourceAsync(stream).AsTask();
                if (await Task.WhenAny(loading, Task.Delay(300)) != loading && version == generation) { busy.Visibility = Visibility.Visible; busy.IsActive = true; }
                await loading;
            }
            catch (Exception e) when (Unavailable(e))
            {
                button.Content = Chip(picture.File);
                button.IsEnabled = false;
                AutomationProperties.SetName(button, $"{picture.File.Name}, Not available on this device");
                AppLog.Write($"sent image preview unavailable: {e.GetType().Name}");
            }
            finally { busy.IsActive = false; busy.Visibility = Visibility.Collapsed; }
        }
        if (version == generation) { drawnImages = true; }
    }

    async Task Enlarge(List<Picture> pictures, int index)
    {
        var image = new Image { Stretch = Stretch.Uniform, MaxWidth = XamlRoot.Size.Width * 0.9 - 48, MaxHeight = Math.Max(44, XamlRoot.Size.Height * 0.9 - 180) };
        var note = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var body = new StackPanel { Spacing = 8, Children = { image, note } };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Content = body, CloseButtonText = "Close", PrimaryButtonText = "Copy", SecondaryButtonText = "Save as",
            DefaultButton = ContentDialogButton.Close,
        };
        dialog.Resources["ContentDialogMaxWidth"] = XamlRoot.Size.Width * 0.9;
        var request = 0;
        var closed = false;
        dialog.Closed += (_, _) => { closed = true; request++; image.Source = null; };
        dialog.Tapped += (_, e) => { if (e.OriginalSource is FrameworkElement { Name: "SmokeLayerBackground" }) { dialog.Hide(); } };
        async Task Show()
        {
            var token = ++request;
            var p = pictures[index];
            dialog.Title = $"{p.File.Name} · {Size(p.Bytes)}";
            note.Text = p.File.Cached is not null ? "A smaller copy. The original is on the machine that ran the session." : "";
            image.Source = null;
            dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = false;
            try
            {
                using var input = File.OpenRead(p.File.Source);
                if (input.Length > 32 * 1024 * 1024) { throw new IOException("Image exceeds the display limit."); }
                using var stream = input.AsRandomAccessStream();
                var decoder = await BitmapDecoder.CreateAsync(stream);
                if ((ulong)decoder.PixelWidth * decoder.PixelHeight > 16_000_000) { throw new IOException("Image exceeds the display limit."); }
                stream.Seek(0);
                var scale = Math.Min(1, Math.Min(image.MaxWidth / decoder.PixelWidth, image.MaxHeight / decoder.PixelHeight));
                var bitmap = new BitmapImage { DecodePixelWidth = Math.Max(1, (int)(decoder.PixelWidth * scale)), DecodePixelHeight = Math.Max(1, (int)(decoder.PixelHeight * scale)) };
                await bitmap.SetSourceAsync(stream);
                if (closed || token != request) { return; }
                image.Width = decoder.PixelWidth * scale;
                image.Height = decoder.PixelHeight * scale;
                image.Source = bitmap;
                dialog.IsPrimaryButtonEnabled = dialog.IsSecondaryButtonEnabled = true;
            }
            catch (Exception e) when (Unavailable(e))
            {
                if (closed || token != request) { return; }
                image.Source = null;
                note.Text = "Not available on this device";
                AppLog.Write($"sent image viewer unavailable: {e.GetType().Name}");
            }
        }
        async Task Action(bool save)
        {
            try
            {
                var p = pictures[index];
                var file = await StorageFile.GetFileFromPathAsync(p.File.Source);
                if (save)
                {
                    // A kept copy is named .png whatever it holds: offer the type its bytes are.
                    var type = p.File.Cached is null ? Path.GetExtension(p.File.Source)
                        : SentThumbnailFetcher.ExtensionOf(await File.ReadAllBytesAsync(p.File.Source)) ?? ".png";
                    var picker = new FileSavePicker { SuggestedFileName = p.File.Cached is null ? p.File.Name : Path.GetFileNameWithoutExtension(p.File.Name) };
                    picker.FileTypeChoices.Add("Image", [type]);
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, MainWindow.CurrentHandle);
                    if (await picker.PickSaveFileAsync() is { } destination) { await file.CopyAndReplaceAsync(destination); }
                }
                else
                {
                    var data = new DataPackage();
                    data.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
                    Clipboard.SetContent(data);
                }
            }
            catch (Exception e) when (Unavailable(e))
            {
                note.Text = save ? "Couldn't save the image." : "Couldn't copy the image.";
                AppLog.Write($"sent image action failed: {e.GetType().Name}");
            }
        }
        dialog.PrimaryButtonClick += async (_, e) => { e.Cancel = true; await Action(false); };
        dialog.SecondaryButtonClick += async (_, e) => { e.Cancel = true; await Action(true); };
        dialog.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key is not (VirtualKey.Left or VirtualKey.Right) || pictures.Count < 2) { return; }
            e.Handled = true;
            index = (index + (e.Key == VirtualKey.Right ? 1 : pictures.Count - 1)) % pictures.Count;
            await Show();
        };
        try { await Show(); await dialog.ShowAsync(); }
        catch (Exception e) when (e is COMException or InvalidOperationException) { AppLog.Write($"sent image dialog failed: {e.GetType().Name}"); }
        finally { image.Source = null; }
    }
}
