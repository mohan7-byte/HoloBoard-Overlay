using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace HoloBoardOverlay.Services;

/// <summary>
/// Optional ultra-lightweight low-FPS (1-5 FPS) AI teacher segmentation service.
/// Completely lazy-loaded: onnxruntime.dll is NEVER loaded unless the user enables Mode D.
/// Gracefully handles missing models, offline downloads, custom local .onnx files,
/// and older CPUs without AVX2 via a native-crash sentinel lock file.
/// </summary>
public sealed class AiSegmentationService : IDisposable
{
    public const string DefaultModelFileName = "mediapipe_selfie_segmentation_landscape.onnx";
    public const string DefaultModelDownloadUrl =
        "https://huggingface.co/onnx-community/mediapipe_selfie_segmentation_landscape/resolve/main/onnx/model.onnx";

    public const string SquareModelFileName = "mediapipe_selfie_segmentation.onnx";
    public const string SquareModelDownloadUrl =
        "https://huggingface.co/onnx-community/mediapipe_selfie_segmentation/resolve/main/onnx/model.onnx";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    private readonly object _stateLock = new();
    private CancellationTokenSource? _cts;
    private Task? _workerTask;

    // Input snapshot submitted by capture thread (double-buffered, pre-allocated)
    private byte[] _pendingBgra = Array.Empty<byte>();
    private int _pendingW;
    private int _pendingH;
    private volatile bool _hasPendingFrame;

    // Output teacher mask (0 = board/background, 255 = teacher), swapped atomically
    private volatile byte[]? _readyMask;
    private volatile int _maskW;
    private volatile int _maskH;

    private volatile bool _enabled;
    private volatile int _targetFps = 3;
    private string _modelPath = string.Empty;
    private string _statusMessage = "OFF (optional — downloads ~452 KB model)";
    private volatile bool _sessionActive;
    private double _lastInferenceMs;
    private bool _disposed;

    public string StatusMessage
    {
        get { lock (_stateLock) return _statusMessage; }
        private set { lock (_stateLock) _statusMessage = value; StatusChanged?.Invoke(value); }
    }

    public bool IsSessionActive => _sessionActive;
    public double LastInferenceMs => Volatile.Read(ref _lastInferenceMs);
    public bool CpuSupportsAvx2 => Avx2.IsSupported;

    public event Action<string>? StatusChanged;

    public static string GetDefaultModelPath()
        => Path.Combine(SettingsService.ModelsDirectory, DefaultModelFileName);

    public string ResolveModelPath(string configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
        {
            return configuredPath;
        }

        string def = GetDefaultModelPath();
        if (File.Exists(def)) return def;

        string sq = Path.Combine(SettingsService.ModelsDirectory, SquareModelFileName);
        if (File.Exists(sq)) return sq;

        return def;
    }

    public bool HasValidModel(string configuredPath)
    {
        string path = ResolveModelPath(configuredPath);
        return File.Exists(path) && new FileInfo(path).Length > 10_000;
    }

    public static bool CheckAndClearCrashGuard()
    {
        try
        {
            if (File.Exists(SettingsService.AiInitLockPath))
            {
                File.Delete(SettingsService.AiInitLockPath);
                return true;
            }
        }
        catch
        {
            // Ignore IO errors.
        }
        return false;
    }

    public void Configure(bool enabled, int fps, string configuredModelPath)
    {
        _targetFps = Math.Clamp(fps, 1, 5);
        string resolved = ResolveModelPath(configuredModelPath);

        bool restartNeeded;
        lock (_stateLock)
        {
            restartNeeded = (enabled != _enabled) || !string.Equals(resolved, _modelPath, StringComparison.OrdinalIgnoreCase);
            _enabled = enabled;
            _modelPath = resolved;
        }

        if (!restartNeeded) return;

        StopWorker();

        if (!enabled)
        {
            _readyMask = null;
            _maskW = 0;
            _maskH = 0;
            StatusMessage = File.Exists(resolved)
                ? $"OFF — model ready ({FormatFileSize(resolved)})"
                : "OFF — no model downloaded";
            return;
        }

        if (!File.Exists(resolved))
        {
            StatusMessage = "Model missing — click Download Model or Load Local .onnx";
            return;
        }

        StartWorker(resolved);
    }

    public void SubmitFrame(byte[] bgra, int width, int height)
    {
        if (!_enabled || !_sessionActive || width <= 0 || height <= 0) return;
        if (_hasPendingFrame) return; // Worker still busy; drop frame safely with zero wait.

        int needed = width * height * 4;
        lock (_stateLock)
        {
            if (_hasPendingFrame) return;
            if (_pendingBgra.Length != needed)
            {
                _pendingBgra = new byte[needed];
            }
            Buffer.BlockCopy(bgra, 0, _pendingBgra, 0, needed);
            _pendingW = width;
            _pendingH = height;
            _hasPendingFrame = true;
        }
    }

    public (byte[]? Mask, int Width, int Height) GetLatestMask()
    {
        if (!_enabled || !_sessionActive) return (null, 0, 0);
        return (_readyMask, _maskW, _maskH);
    }

    public async Task<(bool Success, string PathOrError)> DownloadDefaultModelAsync(
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            Directory.CreateDirectory(SettingsService.ModelsDirectory);
            string targetPath = GetDefaultModelPath();
            string tempPath = targetPath + ".tmp";

            StatusMessage = "Downloading Selfie Segmentation model (~452 KB)...";

            using var response = await Http.GetAsync(DefaultModelDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long totalBytes = response.Content.Headers.ContentLength ?? -1;
            await using var netStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 16384, useAsync: true);

            var buffer = new byte[16384];
            long readTotal = 0;
            int read;
            while ((read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                readTotal += read;
                if (totalBytes > 0)
                {
                    progress?.Report(Math.Clamp((double)readTotal / totalBytes, 0.0, 1.0));
                }
            }

            await fileStream.FlushAsync(ct).ConfigureAwait(false);
            fileStream.Close();

            if (readTotal < 10_000)
            {
                try { File.Delete(tempPath); } catch { }
                StatusMessage = "Download failed: received incomplete file.";
                return (false, "Received incomplete file.");
            }

            File.Move(tempPath, targetPath, overwrite: true);
            StatusMessage = $"Model ready ({FormatFileSize(targetPath)})";
            return (true, targetPath);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Download failed (offline?): {ex.Message}";
            return (false, ex.Message);
        }
    }

    private void StartWorker(string modelPath)
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        StatusMessage = Avx2.IsSupported
            ? "Loading ONNX model..."
            : "Loading ONNX (no AVX2 CPU detected — may not be supported)...";

        _workerTask = Task.Factory.StartNew(
            () => RunWorkerLoop(modelPath, token),
            token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    // Isolated method so JIT does not load Microsoft.ML.OnnxRuntime.dll until Mode D is explicitly enabled.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RunWorkerLoop(string modelPath, CancellationToken token)
    {
        InferenceSession? session = null;
        bool sentinelCreated = false;
        try
        {
            // Crash-guard sentinel: if native STATUS_ILLEGAL_INSTRUCTION hits on Ivy Bridge,
            // next launch detects this lock file and disables AI mode safely.
            try
            {
                Directory.CreateDirectory(SettingsService.AppDataDirectory);
                File.WriteAllText(SettingsService.AiInitLockPath, DateTime.UtcNow.ToString("O"));
                sentinelCreated = true;
            }
            catch { }

            int threads = Math.Clamp(Environment.ProcessorCount / 2, 1, 2);
            using var options = new SessionOptions
            {
                IntraOpNumThreads = threads,
                InterOpNumThreads = 1,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
            };

            session = new InferenceSession(modelPath, options);

            var inputMetaPair = session.InputMetadata.First();
            string inputName = inputMetaPair.Key;
            int[] inDims = inputMetaPair.Value.Dimensions;

            // Detect layout (NCHW vs NHWC) and spatial size robustly.
            bool isNchw = true;
            int inH = modelPath.Contains("landscape", StringComparison.OrdinalIgnoreCase) ? 144 : 256;
            int inW = 256;

            if (inDims.Length == 4)
            {
                if (inDims[1] == 3)
                {
                    isNchw = true;
                    if (inDims[2] > 0) inH = inDims[2];
                    if (inDims[3] > 0) inW = inDims[3];
                }
                else if (inDims[3] == 3)
                {
                    isNchw = false;
                    if (inDims[1] > 0) inH = inDims[1];
                    if (inDims[2] > 0) inW = inDims[2];
                }
            }

            string outputName = session.OutputMetadata.Keys.First();
            int[] tensorShape = isNchw ? new[] { 1, 3, inH, inW } : new[] { 1, inH, inW, 3 };
            float[] inputData = new float[1 * 3 * inH * inW];
            var inputTensor = new DenseTensor<float>(inputData, tensorShape);
            var inputs = new[] { NamedOnnxValue.CreateFromTensor(inputName, inputTensor) };

            byte[] localBgra = Array.Empty<byte>();
            byte[] rawMask = Array.Empty<byte>();
            byte[] tmpMask = Array.Empty<byte>();
            byte[] outMaskA = Array.Empty<byte>();
            byte[] outMaskB = Array.Empty<byte>();
            bool useA = true;
            int lastOutW = 0, lastOutH = 0;

            var sw = new Stopwatch();
            bool clearedSentinel = false;
            _sessionActive = true;
            StatusMessage = $"AI active ({inW}x{inH}, {threads} CPU threads)";

            while (!token.IsCancellationRequested)
            {
                double intervalMs = 1000.0 / Math.Clamp(_targetFps, 1, 5);
                sw.Restart();

                int fw = 0, fh = 0;
                bool gotFrame = false;
                lock (_stateLock)
                {
                    if (_hasPendingFrame)
                    {
                        fw = _pendingW;
                        fh = _pendingH;
                        int bytes = fw * fh * 4;
                        if (localBgra.Length != bytes)
                        {
                            localBgra = new byte[bytes];
                        }
                        Buffer.BlockCopy(_pendingBgra, 0, localBgra, 0, bytes);
                        _hasPendingFrame = false;
                        gotFrame = true;
                    }
                }

                if (gotFrame && fw > 0 && fh > 0)
                {
                    FillInputTensor(localBgra, fw, fh, inputData, inW, inH, isNchw);

                    var inferSw = Stopwatch.StartNew();
                    using var results = session.Run(inputs);
                    inferSw.Stop();
                    double elapsedMs = inferSw.Elapsed.TotalMilliseconds;
                    Volatile.Write(ref _lastInferenceMs, elapsedMs);

                    if (!clearedSentinel && sentinelCreated)
                    {
                        try { File.Delete(SettingsService.AiInitLockPath); } catch { }
                        clearedSentinel = true;
                    }

                    var outTensor = results.First(r => r.Name == outputName).AsTensor<float>();
                    ExtractMaskDimensions(outTensor, inW, inH, out int outW, out int outH, out int outC, out bool outNchw);

                    int count = outW * outH;
                    if (outW != lastOutW || outH != lastOutH)
                    {
                        rawMask = new byte[count];
                        tmpMask = new byte[count];
                        outMaskA = new byte[count];
                        outMaskB = new byte[count];
                        lastOutW = outW;
                        lastOutH = outH;
                    }

                    ExtractPersonMask(outTensor, rawMask, outW, outH, outC, outNchw);

                    byte[] target = useA ? outMaskA : outMaskB;
                    ImageFilterPipeline.SoftBlurMask(rawMask, tmpMask, target, outW, outH);
                    useA = !useA;

                    _maskW = outW;
                    _maskH = outH;
                    _readyMask = target;

                    StatusMessage = $"AI active ({inW}x{inH}) — {elapsedMs:F0} ms/frame @ {_targetFps} FPS";
                }

                int sleepMs = (int)Math.Max(15, intervalMs - sw.Elapsed.TotalMilliseconds);
                token.WaitHandle.WaitOne(sleepMs);
            }
        }
        catch (Exception ex)
        {
            if (sentinelCreated)
            {
                try { File.Delete(SettingsService.AiInitLockPath); } catch { }
            }
            StatusMessage = $"AI error: {ex.Message}";
        }
        finally
        {
            _sessionActive = false;
            _readyMask = null;
            _maskW = 0;
            _maskH = 0;
            session?.Dispose();
        }
    }

    private static void FillInputTensor(byte[] bgra, int srcW, int srcH, float[] dst, int dstW, int dstH, bool isNchw)
    {
        const float inv255 = 1.0f / 255.0f;
        int planeSize = dstW * dstH;

        for (int y = 0; y < dstH; y++)
        {
            int sy = (y * srcH) / dstH;
            if (sy >= srcH) sy = srcH - 1;
            int sRow = sy * srcW * 4;
            int dRow = y * dstW;

            for (int x = 0; x < dstW; x++)
            {
                int sx = (x * srcW) / dstW;
                if (sx >= srcW) sx = srcW - 1;
                int si = sRow + (sx << 2);

                float r = bgra[si + 2] * inv255;
                float g = bgra[si + 1] * inv255;
                float b = bgra[si] * inv255;

                if (isNchw)
                {
                    int di = dRow + x;
                    dst[di] = r;
                    dst[planeSize + di] = g;
                    dst[(planeSize << 1) + di] = b;
                }
                else
                {
                    int di = (dRow + x) * 3;
                    dst[di] = r;
                    dst[di + 1] = g;
                    dst[di + 2] = b;
                }
            }
        }
    }

    private static void ExtractMaskDimensions(
        Tensor<float> t,
        int fallbackW,
        int fallbackH,
        out int outW,
        out int outH,
        out int outC,
        out bool outNchw)
    {
        var dims = t.Dimensions;
        if (dims.Length == 4)
        {
            if (dims[1] <= 2)
            {
                outNchw = true;
                outC = dims[1];
                outH = dims[2];
                outW = dims[3];
                return;
            }
            outNchw = false;
            outH = dims[1];
            outW = dims[2];
            outC = dims[3];
            return;
        }
        if (dims.Length == 3)
        {
            outNchw = true;
            outC = 1;
            outH = dims[1];
            outW = dims[2];
            return;
        }

        outNchw = true;
        outC = 1;
        outW = fallbackW;
        outH = fallbackH;
    }

    private static void ExtractPersonMask(
        Tensor<float> t,
        byte[] dstMask,
        int outW,
        int outH,
        int outC,
        bool outNchw)
    {
        int count = outW * outH;
        bool looksLikeLogits = false;

        int checkStep = Math.Max(1, count / 64);
        if (t is DenseTensor<float> dtCheck)
        {
            var span = dtCheck.Buffer.Span;
            for (int i = 0; i < span.Length; i += checkStep)
            {
                float v = span[i];
                if (v < -0.05f || v > 1.05f)
                {
                    looksLikeLogits = true;
                    break;
                }
            }
        }

        int channelIdx = outC == 2 ? 1 : 0; // If 2-channel [bg, person], take channel 1.
        DenseTensor<float> dt = t as DenseTensor<float> ?? t.ToDenseTensor();
        var span = dt.Buffer.Span;
        int dimsLen = dt.Dimensions.Length;

        if (dimsLen == 4)
        {
            int hw = outH * outW;
            int chOffset = outNchw ? channelIdx * hw : 0;
            for (int y = 0; y < outH; y++)
            {
                int dstRow = y * outW;
                for (int x = 0; x < outW; x++)
                {
                    int srcIdx = outNchw
                        ? chOffset + dstRow + x
                        : (dstRow + x) * outC + channelIdx;
                    float val = span[srcIdx];
                    if (looksLikeLogits)
                    {
                        val = 1.0f / (1.0f + MathF.Exp(-val));
                    }
                    int b = (int)(val * 255.0f);
                    dstMask[dstRow + x] = b <= 0 ? (byte)0 : (b >= 255 ? (byte)255 : (byte)b);
                }
            }
        }
        else if (dimsLen == 3 || span.Length >= count)
        {
            for (int i = 0; i < count; i++)
            {
                float val = span[i];
                if (looksLikeLogits)
                {
                    val = 1.0f / (1.0f + MathF.Exp(-val));
                }
                int b = (int)(val * 255.0f);
                dstMask[i] = b <= 0 ? (byte)0 : (b >= 255 ? (byte)255 : (byte)b);
            }
        }
    }

    private void StopWorker()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_stateLock)
        {
            cts = _cts;
            task = _workerTask;
            _cts = null;
            _workerTask = null;
            _hasPendingFrame = false;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { task?.Wait(TimeSpan.FromSeconds(2)); } catch { }
            cts.Dispose();
        }
    }

    private static string FormatFileSize(string path)
    {
        try
        {
            long bytes = new FileInfo(path).Length;
            if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
            return $"{bytes / 1024.0:F0} KB";
        }
        catch
        {
            return "ready";
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWorker();
    }
}
