using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using PdfiumViewer;

namespace GlancePDF
{
    /// <summary>
    /// PdfiumViewerライブラリを使用してPDFのサムネイル画像を生成するクラス。
    /// 低レベルAPIのReflection呼び出しによる高速レンダリングと、標準APIによる安定したレンダリングを使い分けます。
    /// </summary>
    public static class PdfThumbnailGenerator
    {
        #region Native API Bridge (Reflection)

        /// <summary>
        /// PdfiumViewer内部のNativeMethodsにアクセスするためのアクセサクラス。
        /// 実行のたびにReflectionが発生するのを防ぐため、静的にキャッシュします。
        /// </summary>
        private static class NativeBridge
        {
            public static readonly Type? NativeMethods;
            public static readonly System.Reflection.MethodInfo? FPDF_LoadDocument;
            public static readonly System.Reflection.MethodInfo? FPDF_CloseDocument;
            public static readonly System.Reflection.MethodInfo? FPDF_GetPageCount;
            public static readonly System.Reflection.MethodInfo? FPDF_LoadPage;
            public static readonly System.Reflection.MethodInfo? FPDF_ClosePage;
            public static readonly System.Reflection.MethodInfo? FPDF_GetPageWidth;
            public static readonly System.Reflection.MethodInfo? FPDF_GetPageHeight;
            public static readonly System.Reflection.MethodInfo? FPDF_RenderPageBitmap;
            public static readonly System.Reflection.MethodInfo? FPDFBitmap_CreateEx;
            public static readonly System.Reflection.MethodInfo? FPDFBitmap_Destroy;

            static NativeBridge()
            {
                try
                {
                    NativeMethods = typeof(PdfDocument).Assembly.GetType("PdfiumViewer.NativeMethods");
                    if (NativeMethods == null) return;

                    FPDF_LoadDocument = NativeMethods.GetMethod("FPDF_LoadDocument", new[] { typeof(string), typeof(string) });
                    FPDF_CloseDocument = NativeMethods.GetMethod("FPDF_CloseDocument", new[] { typeof(IntPtr) });
                    FPDF_GetPageCount = NativeMethods.GetMethod("FPDF_GetPageCount", new[] { typeof(IntPtr) });
                    FPDF_LoadPage = NativeMethods.GetMethod("FPDF_LoadPage", new[] { typeof(IntPtr), typeof(int) });
                    FPDF_ClosePage = NativeMethods.GetMethod("FPDF_ClosePage", new[] { typeof(IntPtr) });
                    FPDF_GetPageWidth = NativeMethods.GetMethod("FPDF_GetPageWidth", new[] { typeof(IntPtr) });
                    FPDF_GetPageHeight = NativeMethods.GetMethod("FPDF_GetPageHeight", new[] { typeof(IntPtr) });
                    FPDF_RenderPageBitmap = NativeMethods.GetMethod("FPDF_RenderPageBitmap", new[] { typeof(IntPtr), typeof(IntPtr), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(int) });
                    FPDFBitmap_CreateEx = NativeMethods.GetMethod("FPDFBitmap_CreateEx", new[] { typeof(int), typeof(int), typeof(int), typeof(IntPtr), typeof(int) });
                    FPDFBitmap_Destroy = NativeMethods.GetMethod("FPDFBitmap_Destroy", new[] { typeof(IntPtr) });
                }
                catch { /* 静的コンストラクタ内での例外は握りつぶす */ }
            }

            public static bool IsValid => NativeMethods != null && FPDF_LoadDocument != null && FPDF_LoadPage != null && FPDF_RenderPageBitmap != null;
        }

        #endregion

        #region Public API

        /// <summary>
        /// PDFファイルの1ページ目を非同期でサムネイルとして生成します。
        /// 生成済みの画像はキャッシュから即座に返します。
        /// </summary>
        /// <param name="pdfPath">対象のPDFファイルパス</param>
        /// <param name="targetWidth">サムネイルの基本横幅(px)</param>
        /// <param name="isZoomEnabled">部分拡大表示を有効にするか</param>
        /// <param name="zoomX">拡大の中心横位置 (0.0 - 1.0)</param>
        /// <param name="zoomY">拡大の中心縦位置 (0.0 - 1.0)</param>
        /// <param name="cancellationToken">キャンセル用トークン</param>
        /// <returns>生成されたBitmapSource。失敗時はnull。</returns>
        public static async Task<BitmapSource?> GenerateAsync(
            string pdfPath,
            int targetWidth = 180,
            bool isZoomEnabled = false,
            double zoomX = 0.5,
            double zoomY = 0.0,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // キャッシュ確認（ファイルI/Oを含む）とレンダリングはUIスレッドを塞がないよう別スレッドで実行
            return await Task.Run(() =>
            {
                if (cancellationToken.IsCancellationRequested) return null;

                string cacheKey = ThumbnailCache.CreateKey(pdfPath, targetWidth, isZoomEnabled, zoomX, zoomY);
                if (ThumbnailCache.TryGet(cacheKey, out var cached) && cached != null)
                {
                    return cached;
                }

                var result = Generate(pdfPath, targetWidth, isZoomEnabled, zoomX, zoomY);
                if (result != null)
                {
                    ThumbnailCache.Store(cacheKey, result);
                }

                return result;
            }, cancellationToken).ConfigureAwait(false);
        }

        #endregion

        #region Internal Logic

        /// <summary>
        /// サムネイル生成のメインロジック。高速パス(Reflection)を優先し、失敗時に通常パスへフォールバックします。
        /// </summary>
        private static BitmapSource? Generate(string pdfPath, int targetWidth, bool isZoomEnabled, double zoomX, double zoomY)
        {
            // 1. 高速パス（ページ数が多いPDF向けに、1ページ目のみを遅延読み込み）
            try
            {
                if (NativeBridge.IsValid)
                {
                    var result = RenderFirstPageFast(pdfPath, targetWidth, isZoomEnabled, zoomX, zoomY);
                    if (result != null) return result;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[FastPath] Error for {pdfPath}: {ex.Message}");
            }

            // 2. 通常パス（ライブラリの標準機能を使用）
            try
            {
                return GenerateLegacy(pdfPath, targetWidth, isZoomEnabled, zoomX, zoomY);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[LegacyPath] Error for {pdfPath}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// PDFiumのネイティブAPIを直接叩き、ドキュメント全体をロードせずに1ページ目のみをレンダリングします。
        /// </summary>
        private static BitmapSource? RenderFirstPageFast(string pdfPath, int targetWidth, bool isZoomEnabled, double zoomX, double zoomY)
        {
            // ドキュメントを開く
            IntPtr doc = (IntPtr)NativeBridge.FPDF_LoadDocument!.Invoke(null, new object?[] { pdfPath, null })!;
            if (doc == IntPtr.Zero) return null;

            try
            {
                // ページ数の確認
                int count = (int)NativeBridge.FPDF_GetPageCount!.Invoke(null, new object[] { doc })!;
                if (count == 0) return null;

                // 1ページ目のロード
                IntPtr page = (IntPtr)NativeBridge.FPDF_LoadPage!.Invoke(null, new object[] { doc, 0 })!;
                if (page == IntPtr.Zero) return null;

                try
                {
                    // ページサイズからアスペクト比を計算
                    double pageWidth = (double)NativeBridge.FPDF_GetPageWidth!.Invoke(null, new object[] { page })!;
                    double pageHeight = (double)NativeBridge.FPDF_GetPageHeight!.Invoke(null, new object[] { page })!;
                    float aspectRatio = (float)(pageHeight / pageWidth);

                    // レンダリング解像度の計算
                    int renderWidth = targetWidth * 2;
                    int renderHeight = (int)(renderWidth * aspectRatio);

                    // ズーム時はさらなる高解像度でレンダリング（切り抜き後の鮮明さのため）
                    if (isZoomEnabled)
                    {
                        renderWidth *= 2;
                        renderHeight *= 2;
                    }

                    // 描画用ビットマップの作成
                    using var bitmap = new Bitmap(renderWidth, renderHeight, PixelFormat.Format32bppArgb);
                    
                    // 背景色（白）で初期化
                    using (var g = Graphics.FromImage(bitmap)) g.Clear(Color.White);

                    var data = bitmap.LockBits(new Rectangle(0, 0, renderWidth, renderHeight), ImageLockMode.ReadWrite, bitmap.PixelFormat);
                    try
                    {
                        // PDFium側のビットマップバッファとしてラップ
                        IntPtr fpdfBitmap = (IntPtr)NativeBridge.FPDFBitmap_CreateEx!.Invoke(null, new object[] { renderWidth, renderHeight, 4, data.Scan0, data.Stride })!;
                        try
                        {
                            // ページをレンダリング (Flags: 1=Annotations)
                            NativeBridge.FPDF_RenderPageBitmap!.Invoke(null, new object[] { fpdfBitmap, page, 0, 0, renderWidth, renderHeight, 0, 1 });
                        }
                        finally
                        {
                            NativeBridge.FPDFBitmap_Destroy!.Invoke(null, new object[] { fpdfBitmap });
                        }
                    }
                    finally
                    {
                        bitmap.UnlockBits(data);
                    }

                    // ズーム処理が必要な場合は切り抜きを実行
                    if (isZoomEnabled)
                    {
                        return CropZoomedArea(bitmap, targetWidth * 2, (int)(targetWidth * 2 * aspectRatio), zoomX, zoomY);
                    }

                    return ConvertBitmapToBitmapSource(bitmap);
                }
                finally
                {
                    NativeBridge.FPDF_ClosePage!.Invoke(null, new object[] { page });
                }
            }
            finally
            {
                NativeBridge.FPDF_CloseDocument!.Invoke(null, new object[] { doc });
            }
        }

        /// <summary>
        /// 従来のライブラリ標準機能を使用したレンダリング。
        /// </summary>
        private static BitmapSource? GenerateLegacy(string pdfPath, int targetWidth, bool isZoomEnabled, double zoomX, double zoomY)
        {
            using var document = PdfDocument.Load(pdfPath);
            if (document == null || document.PageCount == 0) return null;

            var pageSize = document.PageSizes[0];
            float aspectRatio = pageSize.Height / pageSize.Width;

            int renderWidth = targetWidth * 2;
            int renderHeight = (int)(renderWidth * aspectRatio);

            if (isZoomEnabled)
            {
                // ズーム時は高画質レンダリング後に切り抜き
                using var fullImage = document.Render(0, renderWidth * 2, renderHeight * 2, 300f, 300f, PdfRenderFlags.Annotations);
                if (!(fullImage is Bitmap fullBitmap)) return null;

                return CropZoomedArea(fullBitmap, renderWidth, renderHeight, zoomX, zoomY);
            }
            else
            {
                using var bitmap = document.Render(0, renderWidth, renderHeight, 200f, 200f, PdfRenderFlags.Annotations);
                return ConvertBitmapToBitmapSource(bitmap);
            }
        }

        /// <summary>
        /// ビットマップから指定された中心座標に基づき、適切な範囲を切り抜きます。
        /// </summary>
        private static BitmapSource? CropZoomedArea(Bitmap source, int cropWidth, int cropHeight, double zoomX, double zoomY)
        {
            int x = (int)(zoomX * source.Width - cropWidth / 2);
            int y = (int)(zoomY * source.Height - cropHeight / 2);

            // 範囲外に出ないようにクランプ
            x = Math.Max(0, Math.Min(x, source.Width - cropWidth));
            y = Math.Max(0, Math.Min(y, source.Height - cropHeight));

            using var cropped = source.Clone(new Rectangle(x, y, cropWidth, cropHeight), source.PixelFormat);
            return ConvertBitmapToBitmapSource(cropped);
        }

        /// <summary>
        /// System.Drawing.Bitmap を WPF の BitmapSource に変換します（別スレッドからの安全なアクセスのためFreeze）。
        /// PNGエンコード/デコードを挟まず、ピクセルバッファを直接コピーする高速パスを使用します。
        /// </summary>
        private static BitmapSource ConvertBitmapToBitmapSource(Image image)
        {
            if (image is Bitmap bitmap)
            {
                Bitmap? converted = null;
                try
                {
                    Bitmap source = bitmap;

                    // キャッシュとWPF側の形式をBgra32に統一する
                    if (bitmap.PixelFormat != PixelFormat.Format32bppArgb)
                    {
                        converted = bitmap.Clone(new Rectangle(0, 0, bitmap.Width, bitmap.Height), PixelFormat.Format32bppArgb);
                        source = converted;
                    }

                    var data = source.LockBits(
                        new Rectangle(0, 0, source.Width, source.Height),
                        ImageLockMode.ReadOnly,
                        PixelFormat.Format32bppArgb);

                    try
                    {
                        int stride = data.Stride;
                        int height = source.Height;
                        byte[] pixels = new byte[stride * height];
                        Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);

                        double dpiX = source.HorizontalResolution > 0 ? source.HorizontalResolution : 96;
                        double dpiY = source.VerticalResolution > 0 ? source.VerticalResolution : 96;

                        var bitmapSource = BitmapSource.Create(
                            source.Width, height, dpiX, dpiY,
                            System.Windows.Media.PixelFormats.Bgra32, null, pixels, stride);
                        bitmapSource.Freeze(); // UIスレッド以外からもアクセス可能にする
                        return bitmapSource;
                    }
                    finally
                    {
                        source.UnlockBits(data);
                    }
                }
                finally
                {
                    converted?.Dispose();
                }
            }

            // Bitmap以外（通常は到達しない）は従来のPNG経由でフォールバック
            using var ms = new MemoryStream();
            image.Save(ms, ImageFormat.Png);
            ms.Seek(0, SeekOrigin.Begin);

            var bitmapImage = new BitmapImage();
            bitmapImage.BeginInit();
            bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
            bitmapImage.StreamSource = ms;
            bitmapImage.EndInit();
            bitmapImage.Freeze();
            return bitmapImage;
        }

        #endregion
    }
}
