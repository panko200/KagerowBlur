using KagerowBlur;
using OpenCvSharp;
using SharpGen.Runtime;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Direct2D1.Effects;
using Vortice.DXGI;
using Vortice.Mathematics;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Player.Video;

#nullable enable
namespace KagerowBlur
{
    internal class KagerowBlurEffectProcessor : IVideoEffectProcessor, IDrawable, IDisposable
    {
        private readonly DisposeCollector disposer = new DisposeCollector();
        private readonly IGraphicsDevicesAndContext devices;
        private readonly KagerowBlurEffect item;
        private readonly AffineTransform2D wrap;
        public ID2D1Image Output { get; }

        private ID2D1Image? inputCurrent;

        // --- OpenCv バッファ ---
        private Mat _grayCurr = new Mat();
        private Mat _flow = new Mat();

        // --- 外部ファイルキャッシュ用 ---
        private string _loadedImagePath = string.Empty;
        private string _loadedVideoPath = string.Empty;
        private Mat? _externalMapCache;
        private VideoCapture? _videoCapture;

        // 変位マップ用
        private byte[]? _mapBytes;
        private ID2D1Bitmap1? _mapBitmap;

        // GPUエフェクト
        private DisplacementMap? _displacementMapEffect;
        private ColorMatrix? _opacityEffect;
        private Border? _borderEffect;

        // 出力キャッシュ
        private ID2D1Bitmap1? _outputBitmapCache;

        public KagerowBlurEffectProcessor(IGraphicsDevicesAndContext devices, KagerowBlurEffect item)
        {
            this.devices = devices;
            this.item = item;
            this.wrap = new AffineTransform2D((ID2D1DeviceContext)devices.DeviceContext);
            this.disposer.Collect(this.wrap);
            this.Output = this.wrap.Output;
            this.disposer.Collect(this.Output);
        }

        public DrawDescription Update(EffectDescription effectDescription)
        {
            if (this.inputCurrent == null)
            {
                this.wrap.SetInput(0, null, true);
                return effectDescription.DrawDescription;
            }

            var dc = (ID2D1DeviceContext)this.devices.DeviceContext;
            int frame = effectDescription.ItemPosition.Frame;
            int duration = effectDescription.ItemDuration.Frame;
            int fps = effectDescription.FPS;

            double amount = this.item.Amount.GetValue(frame, duration, fps);
            int samples = Math.Max(1, (int)this.item.Samples.GetValue(frame, duration, fps));
            double smoothness = this.item.Smoothness.GetValue(frame, duration, fps);
            double angleOffset = this.item.AngleOffset.GetValue(frame, duration, fps);

            if (this.item.MapSource == MapSourceType.ExternalFile)
            {
                string path = this.item.MapFilePath ?? string.Empty;
                string ext = System.IO.Path.GetExtension(path).ToLower();
                bool isVideo = ext == ".mp4" || ext == ".avi" || ext == ".mov" || ext == ".wmv" || ext == ".webm" || ext == ".mkv";

                if (isVideo)
                {
                    if (_loadedVideoPath != path)
                    {
                        _loadedVideoPath = path;
                        _videoCapture?.Dispose();
                        _videoCapture = new VideoCapture(path);
                    }

                    if (_videoCapture != null && _videoCapture.IsOpened())
                    {
                        double videoFps = _videoCapture.Get(VideoCaptureProperties.Fps);
                        double totalFrames = _videoCapture.Get(VideoCaptureProperties.FrameCount);
                        double timeSec = (double)frame / fps;

                        if (videoFps > 0 && totalFrames > 0)
                        {
                            double totalTimeSec = totalFrames / videoFps;
                            timeSec = timeSec % totalTimeSec;
                        }

                        _videoCapture.Set(VideoCaptureProperties.PosMsec, timeSec * 1000.0);

                        _externalMapCache?.Dispose();
                        _externalMapCache = new Mat();
                        if (!_videoCapture.Read(_externalMapCache) || _externalMapCache.Empty())
                        {
                            _externalMapCache?.Dispose();
                            _externalMapCache = null;
                        }
                    }
                }
                else
                {
                    if (_loadedImagePath != path)
                    {
                        _loadedImagePath = path;
                        _externalMapCache?.Dispose();
                        _externalMapCache = null;

                        using var mapBmp = LoadWicBitmap(dc, _loadedImagePath);
                        if (mapBmp != null)
                        {
                            _externalMapCache = BitmapToOpenCvMat(dc, mapBmp);
                        }
                    }
                }
            }

            using var currentBitmap = ConvertToBitmap(dc, this.inputCurrent, out var offset);
            ID2D1Image resultImage = currentBitmap;

            if (Math.Abs(amount) > 0.1)
            {
                using var matCurr = BitmapToOpenCvMat(dc, currentBitmap);
                Mat targetMat = matCurr;
                bool needDisposeTarget = false;

                if (this.item.MapSource == MapSourceType.ExternalFile && _externalMapCache != null && !_externalMapCache.Empty())
                {
                    targetMat = new Mat();
                    Cv2.Resize(_externalMapCache, targetMat, new OpenCvSharp.Size(matCurr.Cols, matCurr.Rows));
                    needDisposeTarget = true;
                }

                if (targetMat.Channels() == 4) Cv2.CvtColor(targetMat, _grayCurr, ColorConversionCodes.BGRA2GRAY);
                else if (targetMat.Channels() == 3) Cv2.CvtColor(targetMat, _grayCurr, ColorConversionCodes.BGR2GRAY);
                else targetMat.CopyTo(_grayCurr);

                if (needDisposeTarget) targetMat.Dispose();

                if (smoothness > 0)
                {
                    double sigma = smoothness;
                    int ksize = ((int)Math.Ceiling(sigma * 3.0)) * 2 + 1;
                    Cv2.GaussianBlur(_grayCurr, _grayCurr, new OpenCvSharp.Size(ksize, ksize), sigma);
                }

                // --- Type 別のベクトル場計算 ---
                if (this.item.Type == VectorBlurType.DirectionCenter)
                {
                    // 中心方向: Sobelを使わず、画像中心へ向かうベクトル場を生成
                    int w = _grayCurr.Cols;
                    int h = _grayCurr.Rows;
                    float cx = w * 0.5f;
                    float cy = h * 0.5f;
                    using var flowX = new Mat(h, w, MatType.CV_32F);
                    using var flowY = new Mat(h, w, MatType.CV_32F);
                    unsafe
                    {
                        float* pX = (float*)flowX.DataPointer;
                        float* pY = (float*)flowY.DataPointer;
                        for (int py = 0; py < h; py++)
                        {
                            for (int px = 0; px < w; px++)
                            {
                                float dx = cx - px;
                                float dy = cy - py;
                                float len = (float)Math.Sqrt(dx * dx + dy * dy);
                                if (len > 0.0001f)
                                {
                                    pX[py * w + px] = dx / len;
                                    pY[py * w + px] = dy / len;
                                }
                                else
                                {
                                    pX[py * w + px] = 0;
                                    pY[py * w + px] = 0;
                                }
                            }
                        }
                    }
                    Cv2.Merge(new[] { flowX, flowY }, _flow);
                }
                else
                {
                    // Sobel勾配ベースのベクトル場
                    using var gradX = new Mat();
                    using var gradY = new Mat();
                    Cv2.Sobel(_grayCurr, gradX, MatType.CV_32F, 1, 0, 3, 1.0);
                    Cv2.Sobel(_grayCurr, gradY, MatType.CV_32F, 0, 1, 3, 1.0);

                    // Perpendicular の場合は AngleOffset を無視
                    double effectiveAngle = (this.item.Type == VectorBlurType.Perpendicular) ? 0.0 : angleOffset;
                    double angleRad = effectiveAngle * Math.PI / 180.0;
                    float cosA = (float)Math.Cos(angleRad);
                    float sinA = (float)Math.Sin(angleRad);

                    using var gX_cos = new Mat();
                    using var gY_sin = new Mat();
                    using var gX_sin = new Mat();
                    using var gY_cos = new Mat();

                    gradX.ConvertTo(gX_cos, MatType.CV_32F, cosA);
                    gradY.ConvertTo(gY_sin, MatType.CV_32F, sinA);
                    gradX.ConvertTo(gX_sin, MatType.CV_32F, sinA);
                    gradY.ConvertTo(gY_cos, MatType.CV_32F, cosA);

                    using var rotX = new Mat();
                    using var rotY = new Mat();
                    Cv2.Subtract(gX_cos, gY_sin, rotX);
                    Cv2.Add(gX_sin, gY_cos, rotY);
                    Cv2.Merge(new[] { rotX, rotY }, _flow);
                }

                UpdateMapBitmapFloat(dc, _flow, this.item.Type);

                if (_mapBitmap != null)
                {
                    if (_displacementMapEffect == null)
                    {
                        _displacementMapEffect = new DisplacementMap(dc);
                        _displacementMapEffect.XChannelSelect = ChannelSelector.R;
                        _displacementMapEffect.YChannelSelect = ChannelSelector.G;
                    }
                    if (_opacityEffect == null) _opacityEffect = new ColorMatrix(dc);
                    if (_borderEffect == null)
                    {
                        _borderEffect = new Border(dc);
                        _borderEffect.EdgeModeX = BorderEdgeMode.Clamp;
                        _borderEffect.EdgeModeY = BorderEdgeMode.Clamp;
                    }

                    _borderEffect.SetInput(0, currentBitmap, true);
                    using var borderOutput = _borderEffect.Output;

                    _displacementMapEffect.SetInput(0, borderOutput, true);
                    _displacementMapEffect.SetInput(1, _mapBitmap, true);

                    using var dispOutput = _displacementMapEffect.Output;
                    _opacityEffect.SetInput(0, dispOutput, true);

                    if (_outputBitmapCache == null || _outputBitmapCache.PixelSize != currentBitmap.PixelSize)
                    {
                        _outputBitmapCache?.Dispose();
                        var props = new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), 96, 96, BitmapOptions.Target);
                        _outputBitmapCache = dc.CreateBitmap(currentBitmap.PixelSize, props);
                    }

                    var oldTarget = dc.Target;
                    dc.Target = _outputBitmapCache;
                    dc.BeginDraw();
                    dc.Clear(new Color4(0, 0, 0, 0));

                    using var finalOutput = _opacityEffect.Output;

                    // Amount(ピクセル)をそのままスケール係数にする
                    float finalScale = (float)(amount * 2.0);

                    for (int i = 0; i < samples; i++)
                    {
                        double ratio = (double)i / Math.Max(1, samples - 1);
                        if (samples == 1) ratio = 0.5;

                        double directionFactor = ratio - 0.5; // -0.5 ~ 0.5 の範囲でスライド

                        _displacementMapEffect.Scale = (float)(finalScale * directionFactor);

                        // ★完全に暗くならない「平均化」のためのアルファブレンド計算
                        // i=0で1.0(100%), i=1で0.5(50%), i=2で0.33(33%)を順次重ねることで完璧な平均画像になる
                        float opacity = 1.0f / (i + 1.0f);

                        // ★RGBは1.0のままで、M44(アルファ)のみを変更する（2重に暗くなるのを防止）
                        var mat = new Matrix5x4 { M11 = 1, M22 = 1, M33 = 1, M44 = opacity };
                        _opacityEffect.Matrix = mat;

                        // ★SourceOver(通常のブレンド)で描画する
                        dc.DrawImage(finalOutput, interpolationMode: InterpolationMode.Linear, compositeMode: CompositeMode.SourceOver);
                    }

                    dc.EndDraw();
                    dc.Target = oldTarget;
                    resultImage = _outputBitmapCache;
                }
            }

            this.wrap.TransformMatrix = Matrix3x2.CreateTranslation(offset);
            this.wrap.SetInput(0, resultImage, true);
            return effectDescription.DrawDescription;
        }

        private ID2D1Bitmap1? LoadWicBitmap(ID2D1DeviceContext dc, string path)
        {
            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return null;
            try
            {
                using var factory = new Vortice.WIC.IWICImagingFactory();
                using var decoder = factory.CreateDecoderFromFileName(path, null, System.IO.FileAccess.Read, Vortice.WIC.DecodeOptions.CacheOnLoad);
                using var frame = decoder.GetFrame(0);
                using var converter = factory.CreateFormatConverter();
                converter.Initialize(frame, Vortice.WIC.PixelFormat.Format32bppPBGRA, Vortice.WIC.BitmapDitherType.None, null, 0.0, Vortice.WIC.BitmapPaletteType.MedianCut);
                var props = new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), 96f, 96f, BitmapOptions.None);
                return dc.CreateBitmapFromWicBitmap(converter, props);
            }
            catch { return null; }
        }

        private void UpdateMapBitmapFloat(ID2D1DeviceContext dc, Mat flow, VectorBlurType blurType)
        {
            int w = flow.Cols;
            int h = flow.Rows;
            int len = w * h;
            int bufferSize = len * 16;
            if (_mapBytes == null || _mapBytes.Length != bufferSize) _mapBytes = new byte[bufferSize];

            unsafe
            {
                float* pFlow = (float*)flow.DataPointer;
                fixed (byte* pDestByte = _mapBytes)
                {
                    float* pDest = (float*)pDestByte;
                    for (int i = 0; i < len; i++)
                    {
                        float fx = pFlow[i * 2 + 0];
                        float fy = pFlow[i * 2 + 1];

                        float length = (float)Math.Sqrt(fx * fx + fy * fy);
                        float nX = 0, nY = 0;

                        if (length > 0.0001f)
                        {
                            nX = fx / length;
                            nY = fy / length;

                            // Type に応じた強度の計算
                            switch (blurType)
                            {
                                case VectorBlurType.ConstantLength:
                                    // 方向のみ使用、長さは常に最大（1.0）
                                    break;

                                case VectorBlurType.DirectionCenter:
                                    // 中心方向: 正規化済みベクトルをそのまま使う
                                    break;

                                case VectorBlurType.DirectionFading:
                                    // エッジから離れるとより急速に減衰
                                    float fadePower = Math.Min(length / 20.0f, 1.0f);
                                    fadePower *= fadePower; // 二乗カーブで急速フェード
                                    nX *= fadePower;
                                    nY *= fadePower;
                                    break;

                                case VectorBlurType.Perpendicular:
                                case VectorBlurType.Natural:
                                default:
                                    // エッジ強度に応じた標準的な減衰
                                    float power = Math.Min(length / 10.0f, 1.0f);
                                    nX *= power;
                                    nY *= power;
                                    break;
                            }
                        }

                        // DisplacementMap用に -1.0~1.0 を 0.0~1.0 に変換
                        float r = (nX * 0.5f) + 0.5f;
                        float g = (nY * 0.5f) + 0.5f;

                        if (r < 0f) r = 0f; if (r > 1f) r = 1f;
                        if (g < 0f) g = 0f; if (g > 1f) g = 1f;

                        pDest[i * 4 + 0] = r;
                        pDest[i * 4 + 1] = g;
                        pDest[i * 4 + 2] = 0.0f;
                        pDest[i * 4 + 3] = 1.0f;
                    }
                }
            }

            if (_mapBitmap == null || _mapBitmap.PixelSize.Width != w || _mapBitmap.PixelSize.Height != h || _mapBitmap.PixelFormat.Format != Format.R32G32B32A32_Float)
            {
                _mapBitmap?.Dispose();
                var props = new BitmapProperties1(new PixelFormat(Format.R32G32B32A32_Float, AlphaMode.Premultiplied), 96, 96, BitmapOptions.None);
                _mapBitmap = dc.CreateBitmap(new SizeI(w, h), props);
            }
            _mapBitmap.CopyFromMemory(_mapBytes, w * 16);
        }

        private ID2D1Bitmap1 ConvertToBitmap(ID2D1DeviceContext dc, ID2D1Image image, out Vector2 offset)
        {
            var localBounds = dc.GetImageLocalBounds(image);
            offset = new Vector2(localBounds.Left, localBounds.Top);
            int w = (int)Math.Ceiling(localBounds.Right - localBounds.Left);
            int h = (int)Math.Ceiling(localBounds.Bottom - localBounds.Top);
            if (w <= 0) w = 1; if (h <= 0) h = 1;
            float dpiX, dpiY; dc.GetDpi(out dpiX, out dpiY);
            var bmpProps = new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), dpiX, dpiY, BitmapOptions.Target);
            var bmp = dc.CreateBitmap(new SizeI(w, h), bmpProps);
            var oldTarget = dc.Target;
            dc.Target = bmp;
            dc.BeginDraw();
            dc.Clear(new Color4(0, 0, 0, 0));
            dc.DrawImage(image, new Vector2(-localBounds.Left, -localBounds.Top));
            dc.EndDraw();
            dc.Target = oldTarget;
            return bmp;
        }

        private Mat BitmapToOpenCvMat(ID2D1DeviceContext dc, ID2D1Bitmap bitmap)
        {
            ID2D1Bitmap1? readableBitmap = null;
            var bmp1 = bitmap.QueryInterfaceOrNull<ID2D1Bitmap1>();
            if (bmp1 != null && (bmp1.Options & BitmapOptions.CpuRead) != BitmapOptions.None) readableBitmap = bmp1;
            else
            {
                bmp1?.Dispose();
                var props = new BitmapProperties1(new PixelFormat(Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), 96f, 96f, BitmapOptions.CannotDraw | BitmapOptions.CpuRead);
                readableBitmap = dc.CreateBitmap(bitmap.PixelSize, props);
                readableBitmap.CopyFromBitmap(bitmap);
            }
            var map = readableBitmap.Map(MapOptions.Read);
            try
            {
                using var tempMat = Mat.FromPixelData(readableBitmap.PixelSize.Height, readableBitmap.PixelSize.Width, MatType.CV_8UC4, map.Bits, map.Pitch);
                return tempMat.Clone();
            }
            finally
            {
                readableBitmap.Unmap();
                if (readableBitmap != bitmap) readableBitmap.Dispose();
            }
        }

        public void ClearInput() => this.wrap.SetInput(0, null, true);
        public void SetInput(ID2D1Image? input) => this.inputCurrent = input;

        public void Dispose()
        {
            this.disposer.Dispose();
            _grayCurr.Dispose();
            _flow.Dispose();
            _videoCapture?.Dispose();
            _externalMapCache?.Dispose();
            _outputBitmapCache?.Dispose();
            _mapBitmap?.Dispose();
            _displacementMapEffect?.SetInput(0, null, true);
            _displacementMapEffect?.SetInput(1, null, true);
            _displacementMapEffect?.Dispose();
            _opacityEffect?.SetInput(0, null, true);
            _opacityEffect?.Dispose();
            _borderEffect?.SetInput(0, null, true);
            _borderEffect?.Dispose();
        }
    }
}