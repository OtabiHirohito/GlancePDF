using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace GlancePDF
{
    /// <summary>
    /// 生成済みサムネイルをメモリとディスクの両方にキャッシュするクラス。
    /// PDFの再レンダリングは非常に高コストなため、同一ファイル・同一設定ではキャッシュを返します。
    /// </summary>
    public static class ThumbnailCache
    {
        // レンダリング内容を変更した場合はこの値を上げてキャッシュを無効化する
        private const int CacheVersion = 2;
        private const string FileExtension = ".thumb";
        private static readonly byte[] Magic = { (byte)'G', (byte)'P', (byte)'T', (byte)'2' };

        private const long MaxMemoryBytes = 96L * 1024 * 1024;   // メモリキャッシュ上限 96MB
        private const long MaxDiskBytes = 512L * 1024 * 1024;    // ディスクキャッシュ上限 512MB
        private const int MaxDiskFiles = 3000;
        private static readonly TimeSpan MaxDiskAge = TimeSpan.FromDays(60);

        private static readonly string CacheDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GlancePDF",
            "ThumbnailCache");

        private static readonly object Sync = new();
        private static readonly Dictionary<string, BitmapSource> Memory = new(StringComparer.Ordinal);
        private static readonly LinkedList<string> LruOrder = new();
        private static long _memoryBytes;
        private static int _cleanupStarted;

        /// <summary>
        /// ファイルの内容・サイズ・更新日時と表示設定からキャッシュキーを作成します。
        /// ファイルが更新されると自動的に別キーになるため、古い画像は使われません。
        /// </summary>
        public static string CreateKey(string pdfPath, int targetWidth, bool isZoomEnabled, double zoomX, double zoomY)
        {
            long size = 0;
            long ticks = 0;
            try
            {
                var info = new FileInfo(pdfPath);
                if (info.Exists)
                {
                    size = info.Length;
                    ticks = info.LastWriteTimeUtc.Ticks;
                }
            }
            catch { /* ファイル情報が取れない場合は0のまま */ }

            var sb = new StringBuilder(256);
            sb.Append(CacheVersion).Append('|')
              .Append(pdfPath.ToLowerInvariant()).Append('|')
              .Append(size).Append('|')
              .Append(ticks).Append('|')
              .Append(targetWidth).Append('|')
              .Append(isZoomEnabled ? 1 : 0);

            if (isZoomEnabled)
            {
                // スライダーの微小な揺れでキャッシュが増えすぎないよう丸める
                sb.Append('|').Append(Math.Round(zoomX, 2).ToString(System.Globalization.CultureInfo.InvariantCulture));
                sb.Append('|').Append(Math.Round(zoomY, 2).ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash);
        }

        /// <summary>
        /// キャッシュからサムネイルを取得します。メモリ→ディスクの順に探します。
        /// </summary>
        public static bool TryGet(string key, out BitmapSource? source)
        {
            lock (Sync)
            {
                if (Memory.TryGetValue(key, out source))
                {
                    Touch(key);
                    return true;
                }
            }

            source = null;
            string path = GetFilePath(key);

            try
            {
                if (!File.Exists(path)) return false;

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
                using var reader = new BinaryReader(stream);

                var magic = reader.ReadBytes(Magic.Length);
                if (magic.Length != Magic.Length || !magic.SequenceEqual(Magic)) return false;

                int width = reader.ReadInt32();
                int height = reader.ReadInt32();
                int byteCount = reader.ReadInt32();

                // 破損・不正なキャッシュを踏まないための sanity check
                if (width <= 0 || height <= 0 || width > 4096 || height > 8192) return false;

                int expected = width * height * 4;
                if (byteCount != expected || stream.Length != stream.Position + expected) return false;

                byte[] pixels = reader.ReadBytes(expected);
                if (pixels.Length != expected) return false;

                var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
                bitmap.Freeze();

                AddMemory(key, bitmap);
                source = bitmap;
                return true;
            }
            catch
            {
                TryDelete(path);
                return false;
            }
        }

        /// <summary>
        /// サムネイルをメモリとディスクへ保存します。
        /// </summary>
        public static void Store(string key, BitmapSource source)
        {
            AddMemory(key, source);

            try
            {
                EnsureCleanup();

                int width = source.PixelWidth;
                int height = source.PixelHeight;
                int stride = width * 4;
                byte[] pixels = new byte[stride * height];
                source.CopyPixels(pixels, stride, 0);

                Directory.CreateDirectory(CacheDirectory);
                string path = GetFilePath(key);
                string tempPath = path + ".tmp";

                using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, FileOptions.SequentialScan))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(Magic);
                    writer.Write(width);
                    writer.Write(height);
                    writer.Write(pixels.Length);
                    writer.Write(pixels);
                }

                File.Move(tempPath, path, overwrite: true);
            }
            catch
            {
                // キャッシュ保存の失敗は致命的ではないので無視
            }
        }

        #region Internal Helpers

        private static string GetFilePath(string key) => Path.Combine(CacheDirectory, key + FileExtension);

        private static void AddMemory(string key, BitmapSource source)
        {
            lock (Sync)
            {
                if (Memory.TryGetValue(key, out var existing))
                {
                    _memoryBytes -= GetByteSize(existing);
                    LruOrder.Remove(key);
                }

                Memory[key] = source;
                _memoryBytes += GetByteSize(source);
                LruOrder.AddFirst(key);

                while (_memoryBytes > MaxMemoryBytes && LruOrder.Last != null)
                {
                    string oldest = LruOrder.Last.Value;
                    LruOrder.RemoveLast();
                    if (Memory.Remove(oldest, out var removed))
                    {
                        _memoryBytes -= GetByteSize(removed);
                    }
                }
            }
        }

        private static long GetByteSize(BitmapSource source)
        {
            return (long)source.PixelWidth * source.PixelHeight * 4;
        }

        private static void Touch(string key)
        {
            if (LruOrder.First != null && LruOrder.First.Value == key) return;

            LruOrder.Remove(key);
            LruOrder.AddFirst(key);
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch { }
        }

        /// <summary>
        /// 古い/増えすぎたディスクキャッシュをバックグラウンドで整理します（1回のみ）。
        /// </summary>
        private static void EnsureCleanup()
        {
            if (System.Threading.Interlocked.Exchange(ref _cleanupStarted, 1) != 0) return;

            _ = Task.Run(() =>
            {
                try
                {
                    if (!Directory.Exists(CacheDirectory)) return;

                    var files = new DirectoryInfo(CacheDirectory)
                        .GetFiles("*" + FileExtension, SearchOption.TopDirectoryOnly)
                        .OrderByDescending(f => f.LastWriteTimeUtc)
                        .ToList();

                    var threshold = DateTime.UtcNow - MaxDiskAge;
                    long totalBytes = 0;
                    for (int i = 0; i < files.Count; i++)
                    {
                        long length = files[i].Length;
                        bool overBudget = totalBytes + length > MaxDiskBytes;

                        if (i >= MaxDiskFiles || files[i].LastWriteTimeUtc < threshold || overBudget)
                        {
                            TryDelete(files[i].FullName);
                        }
                        else
                        {
                            totalBytes += length;
                        }
                    }
                }
                catch { /* キャッシュ整理の失敗は無視 */ }
            });
        }

        #endregion
    }
}
