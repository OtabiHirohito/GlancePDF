using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;

namespace GlancePDF
{
    /// <summary>
    /// Windowsエクスプローラーを監視し、パスやファイル構成の変化を検知するクラス。
    /// Win32 APIによるイベントフックと、Shell COMによる詳細情報取得を組み合わせて動作します。
    /// </summary>
    public class ExplorerWatcher : IDisposable
    {
        #region Win32 API Definitions

        [DllImport("user32.dll")]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(
            uint eventMin, uint eventMax,
            IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc,
            uint idProcess, uint idThread,
            uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType,
            IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

        // WinEvent Constants
        private const uint EVENT_OBJECT_NAMECHANGE = 0x800C; // ウィンドウタイトル（パス）変更
        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003; // アクティブウィンドウ変更
        private const uint WINEVENT_OUTOFCONTEXT   = 0x0000;
        private const uint GA_ROOT                 = 2;      // GetAncestorでルートウィンドウを取得

        #endregion

        #region Fields

        private IntPtr _targetHwnd = IntPtr.Zero;
        private IntPtr _hookHandle = IntPtr.Zero;
        private WinEventDelegate? _winEventDelegate; // GCによる回収防止
        private string _lastPath = string.Empty;
        private string _lastFileListHash = string.Empty;
        private CancellationTokenSource? _pollCts;
        private bool _disposed;
        private bool _autoTrack = true;
        private int _isChecking = 0; // 重複実行防止フラグ (0: idle, 1: running)

        #endregion

        #region Events

        /// <summary>監視対象のパスが変化したときに発生します。</summary>
        public event Action<string>? PathChanged;

        /// <summary>フォルダ内のファイル構成や表示順序が変化したときに発生します。</summary>
        public event Action<List<string>>? OrderChanged;

        #endregion

        #region Properties

        /// <summary>現在監視（ロック）しているウィンドウハンドルを取得します。</summary>
        public IntPtr TargetHwnd => _targetHwnd;

        /// <summary>フォーカスされたエクスプローラーを自動的に追跡するかどうかを設定または取得します。</summary>
        public bool AutoTrack
        {
            get => _autoTrack;
            set => _autoTrack = value;
        }

        #endregion

        #region Public Methods

        /// <summary>
        /// 監視を開始します。
        /// </summary>
        /// <param name="hwnd">特定のウィンドウを固定監視する場合はそのハンドル。Zeroの場合はアクティブウィンドウを待ちます。</param>
        public void StartWatching(IntPtr hwnd = default)
        {
            StopWatching();
            _targetHwnd = hwnd;

            if (hwnd != IntPtr.Zero)
            {
                _lastPath = GetExplorerPath(hwnd);
            }

            // WinEventフックの登録
            _winEventDelegate = OnWinEvent;
            _hookHandle = SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND, EVENT_OBJECT_NAMECHANGE,
                IntPtr.Zero,
                _winEventDelegate,
                0, 0,
                WINEVENT_OUTOFCONTEXT);

            // フォールバック用ポーリング開始
            _pollCts = new CancellationTokenSource();
            _ = PollLoopAsync(_pollCts.Token);

            // 初回チェック
            CheckPathChange();
        }

        /// <summary>
        /// 監視を停止し、リソースを解放します。
        /// </summary>
        public void StopWatching()
        {
            _pollCts?.Cancel();
            _pollCts?.Dispose();
            _pollCts = null;

            if (_hookHandle != IntPtr.Zero)
            {
                UnhookWinEvent(_hookHandle);
                _hookHandle = IntPtr.Zero;
            }
            _targetHwnd = IntPtr.Zero;
            _lastPath = string.Empty;
            _lastFileListHash = string.Empty;
        }

        /// <summary>
        /// 現在監視しているエクスプローラーのパスを取得します。
        /// </summary>
        public string GetCurrentPath()
        {
            if (_targetHwnd == IntPtr.Zero) return string.Empty;
            return GetExplorerPath(_targetHwnd);
        }

        #endregion

        #region Internal Implementation

        /// <summary>
        /// Windowsイベントコールバック。
        /// </summary>
        private void OnWinEvent(IntPtr hook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint thread, uint time)
        {
            // アクティブウィンドウが変わった場合
            if (eventType == EVENT_SYSTEM_FOREGROUND)
            {
                if (_autoTrack && IsExplorerWindow(hwnd))
                {
                    if (_targetHwnd != hwnd)
                    {
                        _targetHwnd = hwnd;
                        CheckPathChange();
                    }
                }
                return;
            }

            // ターゲットウィンドウ、またはその子要素（リストビュー等）のイベントかチェック
            if (_targetHwnd != IntPtr.Zero && (hwnd == _targetHwnd || IsChildOf(hwnd, _targetHwnd)))
            {
                CheckPathChange();
            }
        }

        /// <summary>
        /// イベントを取りこぼした場合のための定期実行ループ。
        /// </summary>
        private async Task PollLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1000, ct); // 最適化：負荷軽減のため1秒に延長
                    CheckPathChange();
                }
                catch (OperationCanceledException) { break; }
                catch { /* Ignore */ }
            }
        }

        /// <summary>
        /// パスやファイルリストの変化を確認し、必要に応じてイベントを通知します。
        /// </summary>
        private void CheckPathChange()
        {
            if (_targetHwnd == IntPtr.Zero) return;

            // 非同期で実行し、二重実行を防止 (Atomic操作)
            if (Interlocked.CompareExchange(ref _isChecking, 1, 0) != 0) return;

            Task.Run(() =>
            {
                try
                {
                    var (path, files) = GetExplorerState(_targetHwnd);
                    if (string.IsNullOrEmpty(path)) return;

                    bool pathChanged = path != _lastPath;
                    string currentHash = string.Join("|", files);
                    bool orderChanged = currentHash != _lastFileListHash;

                    if (pathChanged)
                    {
                        _lastPath = path;
                        _lastFileListHash = currentHash;
                        PathChanged?.Invoke(path);
                    }
                    else if (orderChanged)
                    {
                        _lastFileListHash = currentHash;
                        OrderChanged?.Invoke(files);
                    }
                }
                catch { /* ウィンドウが閉じた際などに発生しうる */ }
                finally
                {
                    _isChecking = 0;
                }
            });
        }

        #endregion

        #region Static Helpers

        /// <summary>
        /// 指定したウィンドウがエクスプローラーかどうかを判定します。
        /// </summary>
        public static bool IsExplorerWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return false;
            var cls = new StringBuilder(256);
            GetClassName(hWnd, cls, 256);
            string className = cls.ToString();
            return className == "CabinetWClass" || className == "ExploreWClass";
        }

        /// <summary>
        /// 指定したエクスプローラーの現在のパスを取得します。
        /// </summary>
        public static string GetExplorerPath(IntPtr hwnd)
        {
            return GetExplorerState(hwnd, includeFiles: false).Path;
        }

        /// <summary>
        /// Shell COMを使用して、エクスプローラーのパスと表示中のファイル一覧を取得します。
        /// </summary>
        public static (string Path, List<string> Files) GetExplorerState(IntPtr hwnd, bool includeFiles = true)
        {
            try
            {
                // Shell.Application オブジェクトの生成
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return (string.Empty, new List<string>());

                var shell = Activator.CreateInstance(shellType);
                if (shell == null) return (string.Empty, new List<string>());

                // 現在開いている全ウィンドウを取得
                var windows = shellType.InvokeMember(
                    "Windows", System.Reflection.BindingFlags.InvokeMethod,
                    null, shell, null) as System.Collections.IEnumerable;

                if (windows == null) return (string.Empty, new List<string>());

                foreach (var win in windows)
                {
                    try
                    {
                        var winType = win.GetType();
                        var hwndinObj = winType.InvokeMember("HWND", System.Reflection.BindingFlags.GetProperty, null, win, null);
                        if (hwndinObj == null) continue;

                        IntPtr winHwnd = new IntPtr(Convert.ToInt64(hwndinObj));
                        if (winHwnd != hwnd) continue;

                        // パスの取得
                        var url = winType.InvokeMember("LocationURL", System.Reflection.BindingFlags.GetProperty, null, win, null)?.ToString();
                        if (string.IsNullOrEmpty(url)) continue;
                        string path = Uri.UnescapeDataString(new Uri(url).LocalPath);

                        if (!includeFiles) return (path, new List<string>());

                        // 表示中のアイテム一覧を取得
                        var document = winType.InvokeMember("Document", System.Reflection.BindingFlags.GetProperty, null, win, null);
                        if (document == null) return (path, new List<string>());

                        var docType = document.GetType();
                        var folder = docType.InvokeMember("Folder", System.Reflection.BindingFlags.GetProperty, null, document, null);
                        if (folder == null) return (path, new List<string>());

                        var itemsObj = folder.GetType().InvokeMember("Items", System.Reflection.BindingFlags.InvokeMethod, null, folder, null);
                        if (itemsObj == null) return (path, new List<string>());

                        // ファイル数が多い場合は、COM経由の低速な列挙を避けてDirectory.GetFilesを使用する (パフォーマンス最適化)
                        var count = (int)itemsObj.GetType().InvokeMember("Count", System.Reflection.BindingFlags.GetProperty, null, itemsObj, null);
                        if (count > 300 && Directory.Exists(path))
                        {
                            var fastFiles = Directory.GetFiles(path, "*.pdf", SearchOption.TopDirectoryOnly)
                                                     .OrderBy(f => f)
                                                     .ToList();
                            return (path, fastFiles);
                        }

                        // COM経由で現在の表示順序（ソート状態）のままファイル名を取得
                        var files = new List<string>();
                        if (itemsObj is System.Collections.IEnumerable itemsEnum)
                        {
                            foreach (var item in itemsEnum)
                            {
                                if (item == null) continue;
                                var itemType = item.GetType();
                                var isFolderObj = itemType.InvokeMember("IsFolder", System.Reflection.BindingFlags.GetProperty, null, item, null);
                                if (isFolderObj is bool isFolder && isFolder) continue;

                                var itemPath = itemType.InvokeMember("Path", System.Reflection.BindingFlags.GetProperty, null, item, null)?.ToString();
                                if (!string.IsNullOrEmpty(itemPath) && itemPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                                {
                                    files.Add(itemPath);
                                }
                            }
                        }

                        return (path, files);
                    }
                    catch { continue; }
                }
            }
            catch { }
            return (string.Empty, new List<string>());
        }

        /// <summary>
        /// ウィンドウの親子関係をチェックします。
        /// </summary>
        private static bool IsChildOf(IntPtr child, IntPtr parent)
        {
            if (child == IntPtr.Zero || parent == IntPtr.Zero) return false;
            return GetAncestor(child, GA_ROOT) == parent;
        }

        #endregion

        public void Dispose()
        {
            if (!_disposed)
            {
                StopWatching();
                _disposed = true;
            }
        }
    }
}
