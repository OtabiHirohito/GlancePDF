using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace GlancePDF
{
    /// <summary>
    /// アプリケーションのメインウィンドウ。
    /// UIの更新管理、エクスプローラー監視の制御、PDFサムネイルの表示ロジックを担当します。
    /// </summary>
    public partial class MainWindow : Window
    {
        #region Constants & Fields

        // 監視ロジック
        private readonly ExplorerWatcher _watcher = new();
        private string _currentDirectory = string.Empty;

        // 非同期処理制御
        private CancellationTokenSource? _loadCts;   // PDFロードキャンセル用
        private CancellationTokenSource? _sliderCts; // UI操作（スライダー）のデバウンス用

        // サムネイルの遅延読み込み制御
        private readonly SemaphoreSlim _thumbSemaphore =
            new(Math.Clamp(Environment.ProcessorCount / 2, 2, 4)); // Pdfiumの同時レンダリング数
        private readonly Dictionary<string, ThumbnailCardState> _thumbCards = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<ThumbnailCardState> _thumbOrder = new();
        private int _thumbGeneration;                // 設定変更時に増加する世代番号
        private int _thumbTotal;                     // 対象PDF数
        private int _thumbLoaded;                    // 表示済みサムネイル数
        private bool _viewportRequestScheduled;
        private bool _isClosed;
        private DateTime _lastStatusUpdateUtc = DateTime.MinValue;

        private sealed class ThumbnailCardState
        {
            public Border Card { get; init; } = null!;
            public string Path { get; set; } = string.Empty;
            public int LoadedGeneration { get; set; } = -1;
            public CancellationTokenSource? LoadCts { get; set; }
        }

        // 設定・状態
        private int _thumbSize = 160;                // 基本サムネイルサイズ
        private AppSettings _settings = new();

        #endregion

        #region Constructor & Lifecycle

        public MainWindow()
        {
            InitializeComponent();

            // 設定のロードと適用
            _settings = AppSettings.Load();
            ApplySettings();

            // エクスプローラー監視イベントの購読
            _watcher.PathChanged += OnExplorerPathChanged;
            _watcher.OrderChanged += OnExplorerOrderChanged;

            // 監視開始
            _watcher.AutoTrack = true;
            _watcher.StartWatching();
            SetStatus(true, "エクスプローラーをクリックしてください");

            // 終了時のリソース解放
            Closed += (_, _) => 
            {
                _isClosed = true;
                _watcher.Dispose();
                _sliderCts?.Cancel();
                _loadCts?.Cancel();
                foreach (var state in _thumbCards.Values) state.LoadCts?.Cancel();
            };
        }

        /// <summary>ウィンドウ終了時に現在の状態を設定ファイルへ保存</summary>
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            UpdateSettingsFromUi();
            _settings.Save();
            base.OnClosing(e);
        }

        #endregion

        #region Window Settings Management

        /// <summary>設定ファイルの内容をUI要素に反映</summary>
        private void ApplySettings()
        {
            Width = _settings.WindowWidth;
            Height = _settings.WindowHeight;
            
            if (_settings.WindowTop >= 0 && _settings.WindowLeft >= 0)
            {
                Top = _settings.WindowTop;
                Left = _settings.WindowLeft;
            }
            else
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            _thumbSize = _settings.ThumbnailSize;
            ThumbSizeSlider.Value = _thumbSize;
            ZoomButton.IsChecked = _settings.IsZoomEnabled;
            ZoomXSlider.Value = _settings.ZoomX;
            ZoomYSlider.Value = _settings.ZoomY;

            if (DepthComboBox != null)
            {
                DepthComboBox.SelectedIndex = Math.Clamp(_settings.MaxSearchDepth, 0, 5);
            }
        }

        /// <summary>UI上の現在の状態を設定オブジェクトへ同期</summary>
        private void UpdateSettingsFromUi()
        {
            if (WindowState == WindowState.Normal)
            {
                _settings.WindowWidth = Width;
                _settings.WindowHeight = Height;
                _settings.WindowTop = Top;
                _settings.WindowLeft = Left;
            }
            _settings.ThumbnailSize = _thumbSize;
            _settings.IsZoomEnabled = ZoomButton.IsChecked ?? false;
            _settings.ZoomX = ZoomXSlider.Value;
            _settings.ZoomY = ZoomYSlider.Value;
            _settings.MaxSearchDepth = DepthComboBox?.SelectedIndex ?? 0;
        }

        private void DepthComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_settings == null || DepthComboBox == null) return;
            
            _settings.MaxSearchDepth = DepthComboBox.SelectedIndex;
            if (!string.IsNullOrEmpty(_currentDirectory))
            {
                _ = LoadDirectoryAsync(_currentDirectory, forceReload: true);
            }
        }

        #endregion

        #region Window Controls (Title Bar)

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2) ToggleMaximize();
            else DragMove();
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
        private void MaximizeButton_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

        private void ToggleMaximize()
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void Window_StateChanged(object sender, EventArgs e)
        {
            if (MaximizeButton == null) return;

            if (WindowState == WindowState.Maximized)
            {
                MaximizeButton.Content = "🗗";
                MaximizeButton.ToolTip = "元に戻す";
            }
            else
            {
                MaximizeButton.Content = "🗖";
                MaximizeButton.ToolTip = "最大化";
            }
        }

        #endregion

        #region Toolbar Event Handlers

        /// <summary>更新ボタン：現在のディレクトリを強制的に再読込</summary>
        private void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            string path = _watcher.GetCurrentPath();
            if (!string.IsNullOrEmpty(path))
            {
                _ = LoadDirectoryAsync(path, forceReload: true);
            }
            else
            {
                MessageBox.Show("エクスプローラーウィンドウを前面に出してください。",
                    "GlancePDF", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        /// <summary>拡大ボタン：部分拡大表示の切り替え</summary>
        private void ZoomButton_Click(object sender, RoutedEventArgs e)
        {
            _settings.IsZoomEnabled = ZoomButton.IsChecked ?? false;
            if (!string.IsNullOrEmpty(_currentDirectory))
            {
                // 画像のみを更新（枠はそのまま）
                _ = LoadDirectoryAsync(_currentDirectory, updateOnly: true);
            }
        }

        /// <summary>ズーム位置スライダー変更：拡大位置を動的に変更（デバウンス付き）</summary>
        private async void ZoomSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_settings == null || ZoomXSlider == null || ZoomYSlider == null) return;

            _settings.ZoomX = ZoomXSlider.Value;
            _settings.ZoomY = ZoomYSlider.Value;

            // スライダーを連続で動かした際の負荷を軽減
            _sliderCts?.Cancel();
            _sliderCts = new CancellationTokenSource();
            var ct = _sliderCts.Token;

            try
            {
                await Task.Delay(500, ct);
                if (!string.IsNullOrEmpty(_currentDirectory) && _settings.IsZoomEnabled)
                {
                    _ = LoadDirectoryAsync(_currentDirectory, updateOnly: true);
                }
            }
            catch (TaskCanceledException) { }
        }

        /// <summary>サイズスライダー変更：サムネイルの表示サイズを動的に変更（デバウンス付き）</summary>
        private async void ThumbSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            _thumbSize = (int)e.NewValue;

            // UI上のカードサイズ（枠）のみを即座に更新してレスポンスを確保
            UpdateUiThumbnailSizes();

            // 停止後に高品質な画像を再生成
            _sliderCts?.Cancel();
            _sliderCts = new CancellationTokenSource();
            var ct = _sliderCts.Token;
            
            try
            {
                await Task.Delay(800, ct);
                if (!string.IsNullOrEmpty(_currentDirectory))
                {
                    _ = LoadDirectoryAsync(_currentDirectory, updateOnly: true);
                }
            }
            catch (TaskCanceledException) { }
        }

        /// <summary>既存のサムネイルカードのUIサイズ（Width/Height）のみを更新</summary>
        private void UpdateUiThumbnailSizes()
        {
            if (ThumbnailPanel == null) return;

            foreach (FrameworkElement child in ThumbnailPanel.Children)
            {
                if (child is Border card)
                {
                    card.Width = _thumbSize + 16;
                    if (card.Child is StackPanel stack)
                    {
                        var imgContainer = stack.Children.OfType<Border>().FirstOrDefault();
                        if (imgContainer != null) imgContainer.Height = (int)(_thumbSize * 1.414);

                        var label = stack.Children.OfType<TextBlock>().FirstOrDefault();
                        if (label != null) label.MaxWidth = _thumbSize + 8;
                    }
                }
            }
        }

        #endregion

        #region Explorer Watcher Callbacks

        private void OnExplorerPathChanged(string newPath)
        {
            Dispatcher.Invoke(() => 
            {
                SetStatus(true, $"追跡中: {Path.GetFileName(newPath.TrimEnd('\\', '/'))}");
                _ = LoadDirectoryAsync(newPath);
            });
        }

        private void OnExplorerOrderChanged(List<string> orderedFiles)
        {
            Dispatcher.Invoke(() => ReorderThumbnails(orderedFiles));
        }

        /// <summary>エクスプローラーの表示順序と同期させる</summary>
        private void ReorderThumbnails(List<string> orderedFiles)
        {
            if (ThumbnailPanel == null) return;

            var currentCards = ThumbnailPanel.Children.OfType<Border>().ToDictionary(b => (string)b.Tag);
            bool changed = false;
            int viewIndex = 0;

            foreach (string path in orderedFiles)
            {
                if (currentCards.TryGetValue(path, out var card))
                {
                    int currentIndex = ThumbnailPanel.Children.IndexOf(card);
                    if (currentIndex != viewIndex)
                    {
                        ThumbnailPanel.Children.RemoveAt(currentIndex);
                        ThumbnailPanel.Children.Insert(viewIndex, card);
                        changed = true;
                    }
                    viewIndex++;
                }
            }

            if (changed) SetStatusBar("表示順序を同期しました");
        }

        #endregion

        #region PDF Loading & Rendering

        /// <summary>ディレクトリ内のPDFを読み込み、サムネイルを生成・配置します。</summary>
        /// <param name="directoryPath">対象パス</param>
        /// <param name="forceReload">ファイル一覧を再取得して強制的に再読込するか</param>
        /// <param name="updateOnly">枠（プレースホルダー）を作らず、既存の画像のみを更新するか</param>
        private async Task LoadDirectoryAsync(string directoryPath, bool forceReload = false, bool updateOnly = false)
        {
            // 不要な再読込の防止
            if (!forceReload && !updateOnly && directoryPath == _currentDirectory) return;
            if (!Directory.Exists(directoryPath)) return;

            _currentDirectory = directoryPath;

            // 前回のロード処理をキャンセル
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = new CancellationTokenSource();
            var ct = _loadCts.Token;

            // 前世代のサムネイル生成をキャンセルし、新しい世代を開始
            foreach (var state in _thumbCards.Values)
            {
                state.LoadCts?.Cancel();
            }
            int generation = ++_thumbGeneration;
            _thumbLoaded = 0;

            CurrentPathText.Text = directoryPath;

            // ファイルリスト取得
            string[] pdfFiles;
            if (_settings.MaxSearchDepth == 0)
            {
                // 階層0の場合はエクスプローラー同期を優先
                var state = ExplorerWatcher.GetExplorerState(_watcher.TargetHwnd);
                pdfFiles = (state.Path == directoryPath && state.Files.Count > 0)
                    ? state.Files.ToArray()
                    : Directory.GetFiles(directoryPath, "*.pdf", SearchOption.TopDirectoryOnly).OrderBy(f => f).ToArray();
            }
            else
            {
                // 階層1以上の場合は再帰検索
                pdfFiles = await Task.Run(() => GetPdfFilesRecursive(directoryPath, _settings.MaxSearchDepth));
            }

            if (ct.IsCancellationRequested) return;

            if (pdfFiles.Length == 0)
            {
                ThumbnailPanel.Children.Clear();
                _thumbCards.Clear();
                _thumbOrder.Clear();
                ShowState("nopdf");
                SetStatusBar("このフォルダにPDFファイルはありません");
                return;
            }

            // UI状態の更新
            if (!updateOnly)
            {
                ShowState("thumbs");
                ThumbnailPanel.Children.Clear();
                _thumbCards.Clear();
                _thumbOrder.Clear();

                // プレースホルダーを先に追加して「順序」を確定させる
                foreach (string pdfPath in pdfFiles)
                {
                    AddThumbnailCard(pdfPath, null);
                }
            }
            else
            {
                // サイズ/ズーム変更時は既存カードを新世代として再読み込み対象にする
                foreach (var state in _thumbCards.Values)
                {
                    state.LoadedGeneration = -1;
                }
            }

            _thumbTotal = pdfFiles.Length;
            _lastStatusUpdateUtc = DateTime.MinValue;

            if (!updateOnly)
            {
                SetStatusBar($"PDF {pdfFiles.Length} 件 — サムネイルを読み込み中...");
            }

            // レイアウトを確定させてから可視範囲のサムネイルだけを要求する
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            if (ct.IsCancellationRequested || generation != _thumbGeneration) return;

            RequestViewportThumbnails();
        }

        /// <summary>
        /// 画面内（前後1画面分の余白を含む）のサムネイルだけを読み込みます。
        /// 大量のPDFがあるフォルダでも、最初の表示を高速にするための遅延読み込みです。
        /// </summary>
        private void RequestViewportThumbnails()
        {
            if (_isClosed || _thumbCards.Count == 0) return;

            var sessionToken = _loadCts?.Token ?? CancellationToken.None;
            if (sessionToken.IsCancellationRequested) return;

            double actualViewportHeight = ThumbScrollViewer.ViewportHeight;
            double viewportHeight = actualViewportHeight > 0 ? actualViewportHeight : 600;
            double offset = ThumbScrollViewer.VerticalOffset;

            // 前後1画面分を先行して読み込む
            double minY = offset - viewportHeight;
            double maxY = offset + viewportHeight * 2;
            int generation = _thumbGeneration;
            int started = 0;

            foreach (var state in _thumbOrder)
            {
                if (state.LoadedGeneration == generation) continue;

                double top;
                double height;
                try
                {
                    top = state.Card.TranslatePoint(new Point(0, 0), ThumbnailPanel).Y;
                    height = state.Card.ActualHeight > 0
                        ? state.Card.ActualHeight
                        : _thumbSize * 1.414 + 40;
                }
                catch
                {
                    continue;
                }

                if (top + height < minY || top > maxY) continue;

                EnsureThumbnailLoaded(state, generation, sessionToken);
                started++;
            }

            // ビューポートが未確定などで対象が1件も無い場合は先頭から数件だけ読む
            if (started == 0 && actualViewportHeight <= 0)
            {
                int fallback = 0;
                foreach (var state in _thumbOrder)
                {
                    if (state.LoadedGeneration == generation) continue;
                    EnsureThumbnailLoaded(state, generation, sessionToken);
                    if (++fallback >= 12) break;
                }
            }
        }

        /// <summary>指定カードのサムネイル生成を（必要なら）開始します。</summary>
        private void EnsureThumbnailLoaded(ThumbnailCardState state, int generation, CancellationToken sessionToken)
        {
            if (state.LoadedGeneration == generation) return;

            // 同一カードの古い生成処理があればキャンセル（Disposeは各タスクの完了時に行う）
            state.LoadCts?.Cancel();

            var cts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            state.LoadCts = cts;
            state.LoadedGeneration = generation;

            int width = _thumbSize;
            bool zoomEnabled = _settings.IsZoomEnabled;
            double zoomX = _settings.ZoomX;
            double zoomY = _settings.ZoomY;

            _ = LoadThumbnailAsync(state, generation, width, zoomEnabled, zoomX, zoomY, cts);
        }

        /// <summary>1枚分のサムネイルを生成してカードへ反映します。</summary>
        private async Task LoadThumbnailAsync(
            ThumbnailCardState state,
            int generation,
            int width,
            bool zoomEnabled,
            double zoomX,
            double zoomY,
            CancellationTokenSource cts)
        {
            var token = cts.Token;
            try
            {
                await _thumbSemaphore.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    token.ThrowIfCancellationRequested();

                    var thumb = await PdfThumbnailGenerator.GenerateAsync(
                        state.Path, width, zoomEnabled, zoomX, zoomY, token).ConfigureAwait(false);

                    if (thumb == null || token.IsCancellationRequested) return;

                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_isClosed || token.IsCancellationRequested) return;
                        if (generation != _thumbGeneration) return;
                        if (!_thumbCards.TryGetValue(state.Path, out var current) ||
                            !ReferenceEquals(current, state)) return;

                        // 既存のカード（またはプレースホルダー）を更新
                        UpdateThumbnailCard(state.Path, thumb);

                        _thumbLoaded++;
                        UpdateLoadStatus(generation);
                    });
                }
                finally
                {
                    _thumbSemaphore.Release();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Debug.WriteLine($"Thumbnail load error for {state.Path}: {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(state.LoadCts, cts)) state.LoadCts = null;
                cts.Dispose();
            }
        }

        private void UpdateLoadStatus(int generation)
        {
            if (generation != _thumbGeneration) return;

            var now = DateTime.UtcNow;
            if (_thumbLoaded < _thumbTotal && (now - _lastStatusUpdateUtc).TotalMilliseconds < 150) return;
            _lastStatusUpdateUtc = now;

            SetStatusBar(_thumbLoaded >= _thumbTotal
                ? $"完了 — {_thumbTotal} 件のPDFを表示しています"
                : $"表示中... {_thumbLoaded} / {_thumbTotal}（スクロールで続きを読み込みます）");
        }

        /// <summary>スクロール/リサイズ時に可視範囲の読み込みを予約します（連続イベントを間引く）。</summary>
        private void ScheduleViewportRequest()
        {
            if (_isClosed || _viewportRequestScheduled) return;

            _viewportRequestScheduled = true;
            Dispatcher.InvokeAsync(() =>
            {
                _viewportRequestScheduled = false;
                RequestViewportThumbnails();
            }, DispatcherPriority.Background);
        }

        private void ThumbScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (e.VerticalChange == 0 && e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0) return;
            ScheduleViewportRequest();
        }

        private void ThumbScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            ScheduleViewportRequest();
        }

        /// <summary>新しいサムネイルカードをパネルに追加</summary>
        private void AddThumbnailCard(string pdfPath, BitmapSource? thumb)
        {
            var card = new Border
            {
                Style   = (Style)Resources["ThumbCardStyle"],
                Width   = _thumbSize + 16,
                ToolTip = pdfPath,
                Tag     = pdfPath
            };

            var stack = new StackPanel { Orientation = Orientation.Vertical };

            // サムネイルコンテナ
            var imgContainer = new Border
            {
                Background    = new SolidColorBrush(Color.FromRgb(0x13, 0x16, 0x20)),
                CornerRadius  = new CornerRadius(6),
                Margin        = new Thickness(8, 8, 8, 6),
                Height        = (int)(_thumbSize * 1.414),
                ClipToBounds  = true
            };

            if (thumb != null)
            {
                var image = new Image { Source = thumb, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                imgContainer.Child = image;
            }
            else
            {
                // ロード中または失敗時のプレースホルダー
                imgContainer.Child = new TextBlock { Text = "📄", FontSize = 36, Opacity = 0.3, 
                                                     HorizontalAlignment = HorizontalAlignment.Center, 
                                                     VerticalAlignment = VerticalAlignment.Center };
            }

            // ファイル名ラベル
            var label = new TextBlock
            {
                Text = Path.GetFileNameWithoutExtension(pdfPath),
                FontSize = 11, Foreground = (SolidColorBrush)Application.Current.Resources["TextSecondaryBrush"],
                Margin = new Thickness(8, 0, 8, 8), TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = TextAlignment.Center, MaxWidth = _thumbSize + 8
            };

            stack.Children.Add(imgContainer);
            stack.Children.Add(label);
            card.Child = stack;

            // 遅延読み込み用にカードとパスの対応を保持
            var state = new ThumbnailCardState { Card = card, Path = pdfPath };
            card.MouseLeftButtonUp += (_, _) => OpenPdf(state.Path);
            card.ContextMenu = CreateThumbnailContextMenu(state);

            ThumbnailPanel.Children.Add(card);
            _thumbCards[pdfPath] = state;
            _thumbOrder.Add(state);
        }

        /// <summary>既存のカードの画像を差し替え（再生成時やプレースホルダーからの更新用）</summary>
        private void UpdateThumbnailCard(string pdfPath, BitmapSource? thumb)
        {
            if (thumb == null) return;
            if (!_thumbCards.TryGetValue(pdfPath, out var state)) return;
            if (state.Card.Child is not StackPanel stack) return;

            var imgContainer = stack.Children.OfType<Border>().FirstOrDefault();
            if (imgContainer == null) return;

            var image = new Image { Source = thumb, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            imgContainer.Child = image;
        }

        /// <summary>ファイルを既定のアプリで開く</summary>
        private static void OpenPdf(string pdfPath)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = pdfPath, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"PDFを開けませんでした:\n{ex.Message}", "エラー", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>サムネイルの右クリックメニューを生成します。</summary>
        private ContextMenu CreateThumbnailContextMenu(ThumbnailCardState state)
        {
            var menu = new ContextMenu
            {
                Style = (Style)Resources["ThumbContextMenuStyle"]
            };
            var itemStyle = (Style)Resources["ThumbContextMenuItemStyle"];

            // 各項目は state.Path を参照するため、リネーム後も新しいパスで動作する
            var openItem = new MenuItem { Header = "開く", Style = itemStyle };
            openItem.Click += (_, _) => OpenPdf(state.Path);

            var renameItem = new MenuItem { Header = "名前の変更", Style = itemStyle };
            renameItem.Click += (_, _) => RenamePdf(state);

            var propertiesItem = new MenuItem { Header = "プロパティ", Style = itemStyle };
            propertiesItem.Click += (_, _) => ShowPdfProperties(state.Path);

            var deleteItem = new MenuItem { Header = "削除", Style = itemStyle };
            deleteItem.Click += (_, _) => DeletePdf(state.Path);

            menu.Items.Add(openItem);
            menu.Items.Add(renameItem);
            menu.Items.Add(propertiesItem);
            menu.Items.Add(deleteItem);
            return menu;
        }

        /// <summary>ダイアログで入力された新しい名前でPDFファイルをリネームします。</summary>
        private void RenamePdf(ThumbnailCardState state)
        {
            string oldPath = state.Path;
            if (!File.Exists(oldPath))
            {
                MessageBox.Show(this, "ファイルが見つかりません。", "GlancePDF",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var dialog = new RenameDialog(Path.GetFileNameWithoutExtension(oldPath)) { Owner = this };
            if (dialog.ShowDialog() != true) return;

            string baseName = dialog.NewFileName;
            if (baseName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                baseName = baseName[..^4].TrimEnd();
            }

            if (string.IsNullOrWhiteSpace(baseName) ||
                baseName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                baseName.EndsWith('.'))
            {
                MessageBox.Show(this, "このファイル名は使用できません。", "GlancePDF",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string directory = Path.GetDirectoryName(oldPath) ?? string.Empty;
            string newName = baseName + ".pdf";
            string newPath = Path.Combine(directory, newName);

            if (string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase)) return;

            if (File.Exists(newPath))
            {
                MessageBox.Show(this, $"「{newName}」は既に存在します。", "GlancePDF",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                File.Move(oldPath, newPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"名前を変更できませんでした:\n{ex.Message}", "エラー",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            UpdateThumbnailPath(state, newPath);
        }

        /// <summary>リネーム後のパスをカード・管理状態・表示ラベルへ反映します。</summary>
        private void UpdateThumbnailPath(ThumbnailCardState state, string newPath)
        {
            string oldPath = state.Path;
            _thumbCards.Remove(oldPath);
            state.Path = newPath;
            _thumbCards[newPath] = state;

            state.Card.Tag = newPath;
            state.Card.ToolTip = newPath;

            if (state.Card.Child is StackPanel stack)
            {
                var label = stack.Children.OfType<TextBlock>().FirstOrDefault();
                if (label != null) label.Text = Path.GetFileNameWithoutExtension(newPath);
            }

            SetStatusBar($"{Path.GetFileName(oldPath)} を {Path.GetFileName(newPath)} に変更しました");
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SHObjectProperties(IntPtr hwnd, uint shopObjectType, string pszObjectName, string? pszPropertyPage);

        private const uint SHOP_FILEPATH = 2;

        /// <summary>Windows標準のファイルプロパティダイアログを表示します。</summary>
        private void ShowPdfProperties(string pdfPath)
        {
            if (!File.Exists(pdfPath))
            {
                MessageBox.Show(this, "ファイルが見つかりません。", "GlancePDF",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                SHObjectProperties(hwnd, SHOP_FILEPATH, pdfPath, null);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"プロパティを表示できませんでした:\n{ex.Message}", "エラー",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>確認後、PDFファイルを削除（ごみ箱へ移動）してサムネイルを一覧から取り除きます。</summary>
        private void DeletePdf(string pdfPath)
        {
            string fileName = Path.GetFileName(pdfPath);
            var result = MessageBox.Show(
                this,
                $"「{fileName}」を削除しますか？\n\n※ ごみ箱に移動します。",
                "削除の確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (result != MessageBoxResult.Yes) return;

            try
            {
                if (File.Exists(pdfPath))
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                        pdfPath,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"削除できませんでした:\n{ex.Message}", "エラー",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            RemoveThumbnailCard(pdfPath);
        }

        /// <summary>指定PDFのサムネイルカードを一覧と管理状態から取り除きます。</summary>
        private void RemoveThumbnailCard(string pdfPath)
        {
            if (!_thumbCards.TryGetValue(pdfPath, out var state)) return;

            state.LoadCts?.Cancel();
            _thumbCards.Remove(pdfPath);
            _thumbOrder.Remove(state);
            ThumbnailPanel.Children.Remove(state.Card);

            if (_thumbTotal > 0) _thumbTotal--;
            if (_thumbLoaded > 0) _thumbLoaded--;

            if (_thumbCards.Count == 0)
            {
                _thumbTotal = 0;
                _thumbLoaded = 0;
                ShowState("nopdf");
                SetStatusBar("このフォルダにPDFファイルはありません");
                return;
            }

            ScheduleViewportRequest();
            SetStatusBar(_thumbLoaded >= _thumbTotal
                ? $"完了 — {_thumbTotal} 件のPDFを表示しています"
                : $"表示中... {_thumbLoaded} / {_thumbTotal}（スクロールで続きを読み込みます）");
        }

        /// <summary>指定された階層まで再帰的にPDFファイルを検索します</summary>
        private string[] GetPdfFilesRecursive(string path, int maxDepth)
        {
            var fileList = new List<(string Path, int Depth)>();
            try
            {
                SearchDirectory(path, 0);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Search error: {ex.Message}");
            }

            // 階層が浅い順（Depthの昇順）、次にファイルパス順でソート
            return fileList.OrderBy(x => x.Depth)
                           .ThenBy(x => x.Path)
                           .Select(x => x.Path)
                           .ToArray();

            void SearchDirectory(string dir, int currentDepth)
            {
                // PDFファイルを追加
                try
                {
                    foreach (var f in Directory.GetFiles(dir, "*.pdf", SearchOption.TopDirectoryOnly))
                    {
                        fileList.Add((f, currentDepth));
                    }
                }
                catch { /* アクセス拒否などは無視 */ }

                // 階層制限内であればサブフォルダを探索
                if (currentDepth < maxDepth)
                {
                    try
                    {
                        foreach (var subDir in Directory.GetDirectories(dir))
                        {
                            SearchDirectory(subDir, currentDepth + 1);
                        }
                    }
                    catch { /* アクセス拒否などは無視 */ }
                }
            }
        }

        #endregion

        #region UI Helpers

        /// <summary>パネルの表示状態（読み込み中、PDFなし、一覧表示など）を切り替え</summary>
        private void ShowState(string state)
        {
            EmptyState.Visibility   = Visibility.Collapsed;
            LoadingState.Visibility = Visibility.Collapsed;
            NoPdfState.Visibility   = Visibility.Collapsed;
            ThumbScrollViewer.Visibility = Visibility.Collapsed;

            switch (state)
            {
                case "empty":   EmptyState.Visibility        = Visibility.Visible; break;
                case "loading": LoadingState.Visibility      = Visibility.Visible; break;
                case "nopdf":   NoPdfState.Visibility        = Visibility.Visible; break;
                case "thumbs":  ThumbScrollViewer.Visibility = Visibility.Visible; break;
            }
        }

        /// <summary>ステータスバーとLED（ドット）の更新</summary>
        private void SetStatus(bool active, string message)
        {
            StatusBarText.Text = message;
            var color = active ? Color.FromRgb(0x38, 0xD9, 0xC0) : Color.FromRgb(0x7B, 0x82, 0xA3);
            StatusDotColor.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(color, TimeSpan.FromMilliseconds(300)));
        }

        private void SetStatusBar(string message) => StatusBarText.Text = message;

        #endregion
    }
}
