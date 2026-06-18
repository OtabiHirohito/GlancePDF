using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Controls;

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
                _watcher.Dispose();
                _sliderCts?.Cancel();
                _loadCts?.Cancel();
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
        /// <param name="forceReload">キャッシュを無視して強制再読込するか</param>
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

            if (pdfFiles.Length == 0)
            {
                ThumbnailPanel.Children.Clear();
                ShowState("nopdf");
                return;
            }

            // UI状態の更新
            if (!updateOnly)
            {
                ShowState("thumbs");
                ThumbnailPanel.Children.Clear();
                
                // プレースホルダーを先に追加して「順序」を確定させる（並列処理での順不同対策）
                foreach (string pdfPath in pdfFiles)
                {
                    AddThumbnailCard(pdfPath, null);
                }
            }

            int loaded = 0;
            var tasks = new List<Task>();

            // 各PDFのサムネイルを非同期かつ並列で生成
            foreach (string pdfPath in pdfFiles)
            {
                if (ct.IsCancellationRequested) break;

                string path = pdfPath;
                var task = Task.Run(async () =>
                {
                    if (ct.IsCancellationRequested) return;
                    
                    // サムネイル生成実行
                    var thumb = await PdfThumbnailGenerator.GenerateAsync(path, _thumbSize, _settings.IsZoomEnabled, _settings.ZoomX, _settings.ZoomY);

                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (ct.IsCancellationRequested) return;

                        // 既存のカード（またはプレースホルダー）を更新
                        UpdateThumbnailCard(path, thumb);
                        
                        loaded++;
                        if (!updateOnly) SetStatusBar($"読み込み中... {loaded} / {pdfFiles.Length}");
                    });
                }, ct);

                tasks.Add(task);

                // 並列実行数を4に制限（UIレスポンスとCPU負荷のバランス）
                if (tasks.Count >= 4)
                {
                    await Task.WhenAny(tasks);
                    tasks.RemoveAll(t => t.IsCompleted);
                }
            }

            await Task.WhenAll(tasks);
            if (ct.IsCancellationRequested) return;

            // 完了処理
            if (ThumbnailPanel.Children.Count == 0) ShowState("nopdf");
            SetStatusBar($"完了 — {ThumbnailPanel.Children.Count} 件のPDFを表示しています");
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
            card.MouseLeftButtonUp += (_, _) => OpenPdf(pdfPath);

            // フェードインアニメーションで登場
            card.Opacity = 0;
            ThumbnailPanel.Children.Add(card);
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }

        /// <summary>既存のカードの画像を差し替え（再生成時やプレースホルダーからの更新用）</summary>
        private void UpdateThumbnailCard(string pdfPath, BitmapSource? thumb)
        {
            var card = ThumbnailPanel.Children.OfType<Border>().FirstOrDefault(b => (string)b.Tag == pdfPath);
            if (card?.Child is StackPanel stack && thumb != null)
            {
                var imgContainer = stack.Children.OfType<Border>().FirstOrDefault();
                if (imgContainer != null)
                {
                    var image = new Image { Source = thumb, Stretch = Stretch.Uniform };
                    RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
                    imgContainer.Child = image;
                }
            }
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
