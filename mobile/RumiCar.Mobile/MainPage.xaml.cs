using Microsoft.Maui.Graphics.Platform;
using RumiCar.Mobile.Core;
using RumiCar.Protocol.Control;
using RumiCar.Protocol.Telemetry;

namespace RumiCar.Mobile;

public partial class MainPage : ContentPage
{
    private readonly DriveSession _session;
    private readonly CameraDrawable _camera = new() { Note = "未接続" };
    private readonly PadDrawable _pad = new();
    private (bool Landscape, bool Narrow)? _arranged;
    private bool _detached;

    public MainPage(DriveSession session)
    {
        InitializeComponent();
        _session = session;
        BindingContext = session.State;
        Camera.Drawable = _camera;
        Pad.Drawable = _pad;
        _pad.Enabled = session.State.ManualEnabled;
        VersionLabel.Text = "RumiCar 走行管理 " + App.Version;
        session.FrameReady += ShowFrame;
        session.ImageStale += ClearImage;
        session.PadMarkerChanged += ShowMarker;
        session.RecordingsChanged += ListRecordings;
        session.State.PropertyChanged += OnStateChanged;
#if ANDROID
        // After the keyboard has closed, MAUI sometimes leaves the page without its bottom inset: the pad then reaches
        // into the strip of the system's home gesture.  Asked for again once the page has its new size.
        Root.SizeChanged += (_, _) => Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(300),
            () => (Root.Handler?.PlatformView as Android.Views.View)?.RequestApplyInsets());
#endif
        ShowTab(0);
        Pad.SizeChanged += (_, _) => Diag("pad size");
        DriveView.SizeChanged += (_, _) => Diag("drive size");
        Root.SizeChanged += (_, _) => Diag("root size");
        session.State.Log.CollectionChanged += (_, _) => { if (session.State.Log.Count > 0) Diag("log " + session.State.Log[0]); };
        session.PadMarkerChanged += m => Diag("marker " + (m is { } p ? $"{p.X:F2},{p.Y:F2}" : "none"));
    }

    /// <summary>The window is gone for good: the session no longer draws here.</summary>
    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        _session.FrameReady -= ShowFrame;
        _session.ImageStale -= ClearImage;
        _session.PadMarkerChanged -= ShowMarker;
        _session.RecordingsChanged -= ListRecordings;
        _session.State.PropertyChanged -= OnStateChanged;
        _camera.Show(null, Array.Empty<OverlayBox>());
    }

    // --- layout: upright the pad is under the image, sideways beside it ------------------------

    /// <summary>Sideways on a small phone there is no room for the connection's state beside the buttons: it goes under them.</summary>
    private const double NarrowWidth = 760;

    protected override void OnSizeAllocated(double width, double height)
    {
        base.OnSizeAllocated(width, height);
        if (width <= 0 || height <= 0) return;
        var landscape = width > height;
        var narrow = landscape && width < NarrowWidth;
        if (_arranged == (landscape, narrow)) return;
        _arranged = (landscape, narrow);
        _session.PadUp();   // the pad goes elsewhere under the finger
        Arrange(landscape, narrow);
    }

    private void Arrange(bool landscape, bool narrow)
    {
        if (landscape)
        {
            // One row: the height is needed for the image and the pad.
            Root.RowDefinitions = [new(GridLength.Auto), new(new GridLength(0)), new(GridLength.Star)];
            Root.ColumnDefinitions = [new(GridLength.Star), new(GridLength.Star)];
            Grid.SetRow(Tabs, 0);
            Grid.SetColumn(Header, 1);
            Header.RowDefinitions = [new(GridLength.Auto), new(GridLength.Auto)];
            Header.RowSpacing = narrow ? 4 : 0;
            Header.ColumnDefinitions = narrow
                ? [new(new GridLength(0)), new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto)]
                : [new(GridLength.Star), new(GridLength.Auto), new(new GridLength(128)), new(GridLength.Auto)];
            Place(ConnectionLabel, narrow ? 1 : 0, 0);
            Grid.SetColumnSpan(ConnectionLabel, narrow ? 4 : 1);
            Place(ConnectButton, 0, 1);
            Place(EStopButton, 0, 2);
            Place(EStopClearButton, 0, 3);
            DriveView.RowDefinitions = [new(GridLength.Star)];
            DriveView.ColumnDefinitions = [new(GridLength.Star), new(GridLength.Star)];
            Place(Camera, 0, 0);
            Place(DriveControls, 0, 1);
        }
        else
        {
            Root.RowDefinitions = [new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Star)];
            Root.ColumnDefinitions = [new(GridLength.Star)];
            Grid.SetRow(Tabs, 1);
            Grid.SetColumn(Header, 0);
            Header.RowDefinitions = [new(GridLength.Auto), new(new GridLength(52))];
            Header.RowSpacing = 8;
            Header.ColumnDefinitions = [new(new GridLength(2, GridUnitType.Star)), new(GridLength.Star)];
            Place(ConnectionLabel, 0, 0);
            Grid.SetColumnSpan(ConnectionLabel, 1);
            Place(ConnectButton, 0, 1);
            Place(EStopButton, 1, 0);
            Place(EStopClearButton, 1, 1);
            DriveView.RowDefinitions = [new(new GridLength(5, GridUnitType.Star)), new(new GridLength(6, GridUnitType.Star))];
            DriveView.ColumnDefinitions = [new(GridLength.Star)];
            Place(Camera, 0, 0);
            Place(DriveControls, 1, 0);
        }
        foreach (View body in new View[] { DriveView, StatusView, RecordingsView, VersionsView, SettingsView, LogView }) Grid.SetColumnSpan(body, landscape ? 2 : 1);
    }

    private static void Place(View view, int row, int column)
    {
        Grid.SetRow(view, row);
        Grid.SetColumn(view, column);
    }

    private void OnTabClicked(object? sender, EventArgs e) => ShowTab(Tabs.Children.IndexOf((IView)sender!));

    private void ShowTab(int index)
    {
        var bodies = new View[] { DriveView, StatusView, RecordingsView, VersionsView, SettingsView, LogView };
        _session.PadUp();   // the pad may go out of sight under the finger
        for (var i = 0; i < bodies.Length; i++)
        {
            bodies[i].IsVisible = i == index;
            var button = (Button)Tabs.Children[i];
            button.FontAttributes = i == index ? FontAttributes.Bold : FontAttributes.None;
            button.BorderColor = (Color)Application.Current!.Resources[i == index ? "Accent" : "Line"];
            button.TextColor = (Color)Application.Current!.Resources[i == index ? "Accent" : "Text"];
            SemanticProperties.SetDescription(button, i == index ? button.Text + "、選択中" : button.Text);
        }
        ListRecordings();
    }

    // --- recordings ------------------------------------------------------------------------------------

    private bool _exporting;

    private async void ListRecordings()
    {
        if (!RecordingsView.IsVisible) return;   // read when the page is opened
        var root = _session.DataRoot;
        try
        {
            var current = _session.RecordingDirectory;
            RecordingsView.ItemsSource = await Task.Run(() => Recordings.List(root, current));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _session.State.AddLog("収録の一覧を読めません: " + ex.Message);
        }
    }

    private void OnRecordClicked(object? sender, EventArgs e) => _session.ToggleRecording();

    /// <summary>「送る」: one ZIP file, handed to the system's share sheet (Files, AirDrop, a cloud folder, mail ...).</summary>
    private async void OnSendRecordingClicked(object? sender, EventArgs e)
    {
        if (_exporting || (sender as Button)?.CommandParameter is not Recording recording) return;
        if (recording.Directory == _session.RecordingDirectory)
        {
            await DisplayAlertAsync("収録中です", "収録を停止してから送ってください。", "OK");
            return;
        }
        _exporting = true;
        ExportStatus.IsVisible = true;
        ExportStatus.Text = "ZIP ファイルを作成しています…";
        try
        {
            // A folder for each file: the application that took the one before may still be reading it.
            var exports = Path.Combine(FileSystem.CacheDirectory, "export");
            var folder = Path.Combine(exports, DateTime.UtcNow.ToString("yyyyMMdd-HHmmssfff"));
            var progress = new Progress<int>(p => ExportStatus.Text = $"ZIP ファイルを作成しています… {p}%");
            var file = await Task.Run(() =>
            {
                Recordings.DeleteOldExports(exports, TimeSpan.FromHours(6));
                return Recordings.Export(recording, folder, progress, CancellationToken.None);
            });
            ExportStatus.Text = Path.GetFileName(file) + " を作成しました";
            await Share.Default.RequestAsync(new ShareFileRequest(Path.GetFileName(file), new ShareFile(file, "application/zip"))
            {
                PresentationSourceBounds = sender is View v ? new Rect(0, 0, v.Width, v.Height) : Rect.Zero,   // iPad
            });
        }
        catch (Exception ex)
        {
            ExportStatus.Text = "作成できません: " + ex.Message;
            _session.State.AddLog("収録の書き出しに失敗: " + ex.Message);
        }
        finally
        {
            _exporting = false;
        }
    }

    private async void OnDeleteRecordingClicked(object? sender, EventArgs e)
    {
        if ((sender as Button)?.CommandParameter is not Recording recording) return;
        if (recording.Directory == _session.RecordingDirectory)
        {
            await DisplayAlertAsync("収録中です", "収録を停止してから削除してください。", "OK");
            return;
        }
        if (!await DisplayAlertAsync("収録の削除", $"{recording.Title}\n{recording.Details}\n\nこのスマホから削除します。元に戻せません。", "削除", "キャンセル")) return;
        try
        {
            await Task.Run(() => Recordings.Delete(recording));
        }
        catch (Exception ex)
        {
            _session.State.AddLog("収録の削除に失敗: " + ex.Message);
        }
        ListRecordings();
    }

    // --- versions -----------------------------------------------------------------------------------------

    private async void OnSendFileClicked(object? sender, EventArgs e)
    {
        try
        {
            // No filter: how a ZIP or Python file is called differs between the sources a phone offers.
            var picked = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "車に送るファイル（ZIP または drive.py）" });
            if (picked is null) return;
            // The picker may have put the application in the background: the connection is made again first.
            for (var i = 0; i < 100 && !_session.State.CanChangeVersions; i++) await Task.Delay(100);
            if (!_session.State.CanChangeVersions)
            {
                _session.State.PushStatus = "送信できません: 車に接続していません";
                return;
            }
            using var content = new MemoryStream();   // a ZIP file is read from its end, which not every source can do
            await using (var stream = await picked.OpenReadAsync())
            {
                var buffer = new byte[81920];
                for (int n; (n = await stream.ReadAsync(buffer)) > 0;)
                {
                    content.Write(buffer, 0, n);
                    if (content.Length > SendFile.MaxBytes) throw new InvalidDataException($"ファイルが大きすぎます（{SendFile.MaxBytes / (1024 * 1024)} MB まで）");
                }
            }
            content.Position = 0;
            await _session.SendFileAsync(content, picked.FileName, Path.Combine(FileSystem.CacheDirectory, "send"));
        }
        catch (Exception ex)
        {
            _session.State.PushStatus = "ファイルを読めません: " + ex.Message;
        }
    }

    private async void OnActivateClicked(object? sender, EventArgs e)
    {
        if ((sender as Button)?.CommandParameter is VersionItem item) await _session.ActivateAsync(item);
    }

    private async void OnDeleteVersionClicked(object? sender, EventArgs e)
    {
        if ((sender as Button)?.CommandParameter is not VersionItem item) return;
        if (await DisplayAlertAsync("削除の確認", $"{item.Title} を車から削除します。よろしいですか？", "削除", "キャンセル")) await _session.DeleteVersionAsync(item);
    }

    private async void OnRollbackPackClicked(object? sender, EventArgs e) => await _session.RollbackAsync("pack");
    private async void OnRollbackLogicClicked(object? sender, EventArgs e) => await _session.RollbackAsync("logic");

    /// <summary>Back (Android): to 「走行」 first; while the car is in use it does not close the application.</summary>
    protected override bool OnBackButtonPressed()
    {
        if (!DriveView.IsVisible)
        {
            ShowTab(0);
            return true;
        }
        return !_session.State.Idle || base.OnBackButtonPressed();
    }

    // --- what the session shows --------------------------------------------------------------------

    private void ShowFrame(TelemetryFrame frame, IReadOnlyList<OverlayBox> boxes)
    {
        if (frame.Jpeg.Length == 0 || !DriveView.IsVisible) return;   // nothing new to see: no decoding either
        Microsoft.Maui.Graphics.IImage image;
        try
        {
            using var stream = new MemoryStream(frame.Jpeg, writable: false);
            image = PlatformImage.FromStream(stream);
            if (image.Width <= 0) return;
        }
        catch (Exception)
        {
            return;   // a damaged picture: the next frame follows at once
        }
        _camera.Show(image, boxes);
        Camera.Invalidate();
    }

    private void ClearImage()
    {
        _camera.Note = !_session.State.ShowImage ? "画像表示はオフ" : _session.State.Idle ? "未接続" : "画像を待っています";
        _camera.Show(null, Array.Empty<OverlayBox>());
        Camera.Invalidate();
    }

    private void ShowMarker((double X, double Y)? marker)
    {
        _pad.Marker = marker;
        Pad.Invalidate();
    }

    private void OnStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DriveState.ManualEnabled):
                _pad.Enabled = _session.State.ManualEnabled;
                Pad.Invalidate();
                break;
            case nameof(DriveState.Phase):
                if (!_session.State.Connected) ClearImage();
                break;
        }
    }

    // --- controls -------------------------------------------------------------------------------------

    private async void OnConnectClicked(object? sender, EventArgs e) => await _session.ToggleConnectionAsync();
    // On the press, not on the release of the button.
    private async void OnEStopPressed(object? sender, EventArgs e) => await _session.EStopAsync();
    private async void OnEStopClearClicked(object? sender, EventArgs e) => await _session.EStopClearAsync();
    private async void OnModeAutoClicked(object? sender, EventArgs e) => await _session.SetModeAsync(DriveMode.Auto);
    private async void OnModeManualClicked(object? sender, EventArgs e) => await _session.SetModeAsync(DriveMode.Manual);
    private async void OnModeRecordClicked(object? sender, EventArgs e) => await _session.SetModeAsync(DriveMode.RecordOnly);

    private static readonly System.Diagnostics.Stopwatch DiagClock = System.Diagnostics.Stopwatch.StartNew();
    private void Diag(string what)
    {
        var line = $"PADLOG {DateTime.Now:HH:mm:ss.fff} {what} pad {Pad.X:F1},{Pad.Y:F1} {Pad.Width:F1}x{Pad.Height:F1} drive {DriveView.X:F1},{DriveView.Y:F1} {DriveView.Width:F1}x{DriveView.Height:F1} root {Root.Width:F1}x{Root.Height:F1}";
#if ANDROID
        var at = new int[2];
        (Pad.Handler?.PlatformView as Android.Views.View)?.GetLocationOnScreen(at);
        Android.Util.Log.Info("RumiCar", line + $" screen {at[0]},{at[1]}");
#else
        try { File.AppendAllText("/tmp/padlog.txt", line + "\n"); } catch (Exception) { }
#endif
    }
    private static string T(TouchEventArgs e) => string.Join(" ", e.Touches.Select(t => $"({t.X:F1},{t.Y:F1})"));

    private void OnPadStart(object? sender, TouchEventArgs e)
    {
        Diag("start " + T(e));
        if (Position(e) is { } p) _session.PadDown(p.X, p.Y);
    }

    private void OnPadDrag(object? sender, TouchEventArgs e)
    {
        Diag("drag " + T(e));
        // Which finger is which is not told: with a second one the position would jump, so the car stops.
        if (e.Touches.Length > 1) _session.PadUp();
        else if (Position(e) is { } p) _session.PadMove(p.X, p.Y);
    }

    private void OnPadEnd(object? sender, TouchEventArgs e) { Diag("end " + T(e)); _session.PadUp(); }
    private void OnPadCancel(object? sender, EventArgs e) { Diag("cancel"); _session.PadUp(); }

    /// <summary>−1..+1 from the pad's centre, x to the right and y up (outside the pad: beyond 1, clamped by ManualInput).</summary>
    private (double X, double Y)? Position(TouchEventArgs e)
    {
        if (e.Touches.Length == 0 || Pad.Width <= 0 || Pad.Height <= 0) return null;
        return (e.Touches[0].X / Pad.Width * 2 - 1, 1 - e.Touches[0].Y / Pad.Height * 2);
    }
}
