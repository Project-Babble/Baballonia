using OpenCvSharp;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Baballonia.FastCorruptionDetector;

public class CorruptionResult
{
    public bool LeftCorrupted { get; set; }
    public bool RightCorrupted { get; set; }
    public double LeftValue { get; set; }
    public double RightValue { get; set; }
    public double LeftThreshold { get; set; }
    public double RightThreshold { get; set; }
}

public class DetectionStats
{
    public int TotalFrames { get; set; }
    public int CorruptedLeft { get; set; }
    public int CorruptedRight { get; set; }
    public double CorruptionRateLeft { get; set; }
    public double CorruptionRateRight { get; set; }
    public double BaseThreshold { get; set; }
    public double CurrentThreshold { get; set; }
    public int ThresholdUpdates { get; set; }
    public bool AdaptiveEnabled { get; set; }
}

public class FastCorruptionDetector(
    double threshold = 0.022669,
    bool useAdaptive = true,
    int adaptationWindow = 100) : IDisposable
{
    private readonly double _baseThreshold = threshold;
    private double _currentThreshold = threshold;

    private readonly object _syncLock = new();
    private readonly double[] _ringBuffer = adaptationWindow > 0 ? new double[adaptationWindow] : [];
    private readonly double[] _sortedValues = adaptationWindow > 0 ? new double[adaptationWindow] : [];
    private int _ringHead;
    private int _historyCount;

    private Mat? _gray;
    private Mat? _grayRight;
    private Mat? _normalized;
    private Mat? _rowMeans;
    private double[] _rowMeansBuffer = [];
    private ulong[] _leftRowSums = [];
    private ulong[] _rightRowSums = [];
    private long _cachedLeftKey;
    private int _cachedLeftRows, _cachedLeftCols;
    private long _cachedRightKey;
    private int _cachedRightRows, _cachedRightCols;

    private int _totalFrames;
    private int _detectedCorruptedLeft;
    private int _detectedCorruptedRight;
    private int _thresholdUpdates;

    private static Mat ToSingleChannel(Mat image, ref Mat? scratch)
    {
        switch (image.Channels())
        {
            case 1:
                return image;
            case 3:
                scratch ??= new Mat();
                Cv2.CvtColor(image, scratch, ColorConversionCodes.BGR2GRAY);
                return scratch;
            default:
                // The original Cv2.Mean(row).Val0 used the first channel for other layouts.
                scratch ??= new Mat();
                Cv2.ExtractChannel(image, scratch, 0);
                return scratch;
        }
    }

    private double[] EnsureRowMeansBuffer(int rows)
    {
        if (_rowMeansBuffer.Length < rows)
            _rowMeansBuffer = new double[rows];
        return _rowMeansBuffer;
    }

    private unsafe double CalculateRowPatternConsistency(Mat image)
    {
        int rows = image.Rows;
        int cols = image.Cols;
        if (rows <= 1 || cols == 0)
            return 0.0;

        var gray = ToSingleChannel(image, ref _gray);
        if (gray.Type() == MatType.CV_8UC1)
        {
            var means = EnsureRowMeansBuffer(rows);
            byte* basePtr = gray.DataPointer;
            long step = gray.Step();
            double invDenom = 1.0 / (cols * 255.0);
            for (int r = 0; r < rows; r++)
                means[r] = SumRowBytes(basePtr + r * step, cols) * invDenom;
            GC.KeepAlive(gray);
            return VarianceFromRowMeans(means.AsSpan(0, rows));
        }

        _normalized ??= new Mat();
        _rowMeans ??= new Mat();
        gray.ConvertTo(_normalized, MatType.CV_32F, 1.0 / 255.0);
        Cv2.Reduce(_normalized, _rowMeans, ReduceDimension.Column, ReduceTypes.Avg, MatType.CV_64F);
        return VarianceFromRowMeans(_rowMeans.AsSpan<double>());
    }

    private unsafe double CalculateRowPatternConsistencyPair(Mat left, Mat right, long leftKey, long rightKey)
    {
        if (ReferenceEquals(left, right))
            return CalculateRowPatternConsistency(left);

        int leftRows = left.Rows;
        int leftCols = left.Cols;
        int rightRows = right.Rows;
        int rightCols = right.Cols;
        if (leftRows <= 1 || leftCols == 0 || rightRows <= 1 || rightCols == 0)
            return 0.0;

        bool leftHit = leftKey != 0 &&
                       _cachedLeftKey == leftKey &&
                       _cachedLeftRows == leftRows &&
                       _cachedLeftCols == leftCols;
        bool rightHit = rightKey != 0 &&
                        _cachedRightKey == rightKey &&
                        _cachedRightRows == rightRows &&
                        _cachedRightCols == rightCols;

        Mat? leftGray = null;
        Mat? rightGray = null;

        if (!leftHit)
        {
            leftGray = ToSingleChannel(left, ref _gray);
            if (leftGray.Type() != MatType.CV_8UC1)
            {
                _cachedLeftKey = 0;
                rightGray = ToSingleChannel(right, ref _grayRight);
                return (CalculateRowPatternConsistency(leftGray) + CalculateRowPatternConsistency(rightGray)) * 0.5;
            }
        }

        if (!rightHit)
        {
            rightGray = ToSingleChannel(right, ref _grayRight);
            if (rightGray.Type() != MatType.CV_8UC1)
            {
                _cachedRightKey = 0;
                leftGray ??= ToSingleChannel(left, ref _gray);
                return (CalculateRowPatternConsistency(leftGray) + CalculateRowPatternConsistency(rightGray)) * 0.5;
            }
        }

        if (!leftHit)
        {
            if (_leftRowSums.Length < leftRows)
                _leftRowSums = new ulong[leftRows];

            byte* leftBase = leftGray!.DataPointer;
            long leftStep = leftGray.Step();
            for (int r = 0; r < leftRows; r++)
                _leftRowSums[r] = SumRowBytes(leftBase + r * leftStep, leftCols);
            GC.KeepAlive(leftGray);

            _cachedLeftKey = leftKey;
            _cachedLeftRows = leftRows;
            _cachedLeftCols = leftCols;
        }

        if (!rightHit)
        {
            if (_rightRowSums.Length < rightRows)
                _rightRowSums = new ulong[rightRows];

            byte* rightBase = rightGray!.DataPointer;
            long rightStep = rightGray.Step();
            for (int r = 0; r < rightRows; r++)
                _rightRowSums[r] = SumRowBytes(rightBase + r * rightStep, rightCols);
            GC.KeepAlive(rightGray);

            _cachedRightKey = rightKey;
            _cachedRightRows = rightRows;
            _cachedRightCols = rightCols;
        }

        int rows = Math.Min(leftRows, rightRows);
        var means = EnsureRowMeansBuffer(rows);

        if (leftRows == rightRows && leftCols == rightCols)
        {
            double invDenom = 1.0 / (2.0 * leftCols * 255.0);
            for (int r = 0; r < rows; r++)
                means[r] = (_leftRowSums[r] + _rightRowSums[r]) * invDenom;
        }
        else
        {
            double invLeft = 0.5 / (leftCols * 255.0);
            double invRight = 0.5 / (rightCols * 255.0);
            for (int r = 0; r < rows; r++)
            {
                int lr = leftRows == rows ? r : (int)((long)r * leftRows / rows);
                int rr = rightRows == rows ? r : (int)((long)r * rightRows / rows);
                means[r] = _leftRowSums[lr] * invLeft + _rightRowSums[rr] * invRight;
            }
        }

        return VarianceFromRowMeans(means.AsSpan(0, rows));
    }

    private static double VarianceFromRowMeans(ReadOnlySpan<double> means)
    {
        int diffs = means.Length - 1;
        double mean = (means[^1] - means[0]) / diffs;
        double squaredError = 0;
        for (int i = 1; i < means.Length; i++)
        {
            var centered = means[i] - means[i - 1] - mean;
            squaredError += centered * centered;
        }
        return Math.Sqrt(squaredError / diffs);
    }

    private static unsafe ulong SumRowBytes(byte* row, int cols)
    {
        ulong sum = 0;
        int x = 0;

        if (Avx512BW.IsSupported && cols >= 64)
        {
            var zero = Vector512<byte>.Zero;
            var acc = Vector512<ulong>.Zero;
            for (; x <= cols - 64; x += 64)
            {
                var sad = Avx512BW.SumAbsoluteDifferences(Vector512.Load(row + x), zero).AsUInt64();
                acc = Avx512F.Add(acc, sad);
            }
            var sum256 = Avx2.Add(acc.GetLower(), acc.GetUpper());
            var sum128 = Sse2.Add(sum256.GetLower(), sum256.GetUpper());
            sum += sum128.GetElement(0) + sum128.GetElement(1);
        }

        if (Avx2.IsSupported && x <= cols - 32)
        {
            var zero = Vector256<byte>.Zero;
            var acc = Vector256<ulong>.Zero;
            for (; x <= cols - 32; x += 32)
            {
                var sad = Avx2.SumAbsoluteDifferences(Avx.LoadVector256(row + x), zero).AsUInt64();
                acc = Avx2.Add(acc, sad);
            }
            var sum128 = Sse2.Add(acc.GetLower(), acc.GetUpper());
            sum += sum128.GetElement(0) + sum128.GetElement(1);
        }

        if (Sse2.IsSupported && x <= cols - 16)
        {
            var zero = Vector128<byte>.Zero;
            var acc = Vector128<ulong>.Zero;
            for (; x <= cols - 16; x += 16)
            {
                var sad = Sse2.SumAbsoluteDifferences(Sse2.LoadVector128(row + x), zero).AsUInt64();
                acc = Sse2.Add(acc, sad);
            }
            sum += acc.GetElement(0) + acc.GetElement(1);
        }
        else if (AdvSimd.IsSupported && x <= cols - 16)
        {
            var acc = Vector128<uint>.Zero;
            for (; x <= cols - 16; x += 16)
            {
                var pair16 = AdvSimd.AddPairwiseWidening(Vector128.Load(row + x));
                acc = AdvSimd.AddPairwiseWideningAndAdd(acc, pair16);
            }
            sum += (ulong)acc.GetElement(0) + acc.GetElement(1) + acc.GetElement(2) + acc.GetElement(3);
        }
        else if (Vector128.IsHardwareAccelerated && x <= cols - 16)
        {
            var acc = Vector128<uint>.Zero;
            for (; x <= cols - 16; x += 16)
            {
                var (lo16, hi16) = Vector128.Widen(Vector128.Load(row + x));
                var (lo32, hi32) = Vector128.Widen(lo16 + hi16);
                acc += lo32 + hi32;
            }
            sum += (ulong)acc.GetElement(0) + acc.GetElement(1) + acc.GetElement(2) + acc.GetElement(3);
        }

        for (; x < cols; x++)
            sum += row[x];

        return sum;
    }

    private void UpdateAdaptiveThreshold(double value)
    {
        if (!useAdaptive || adaptationWindow <= 0)
            return;

        if (_historyCount == adaptationWindow)
        {
            double oldest = _ringBuffer[_ringHead];
            _ringBuffer[_ringHead] = value;
            _ringHead++;
            if (_ringHead == adaptationWindow)
                _ringHead = 0;

            if (oldest != value)
            {
                var sorted = _sortedValues.AsSpan(0, _historyCount);
                int removeIdx = sorted.BinarySearch(oldest);
                if (removeIdx < 0)
                {
                    _ringBuffer.AsSpan(0, _historyCount).CopyTo(sorted);
                    sorted.Sort();
                }
                else if (value > oldest)
                {
                    int tailLen = _historyCount - removeIdx - 1;
                    int rel = tailLen > 0 ? sorted.Slice(removeIdx + 1, tailLen).BinarySearch(value) : 0;
                    int shift = rel < 0 ? ~rel : rel;
                    if (shift > 0)
                        Array.Copy(_sortedValues, removeIdx + 1, _sortedValues, removeIdx, shift);
                    _sortedValues[removeIdx + shift] = value;
                }
                else
                {
                    int rel = removeIdx > 0 ? sorted.Slice(0, removeIdx).BinarySearch(value) : 0;
                    int target = rel < 0 ? ~rel : rel;
                    int shift = removeIdx - target;
                    if (shift > 0)
                        Array.Copy(_sortedValues, target, _sortedValues, target + 1, shift);
                    _sortedValues[target] = value;
                }
            }
        }
        else
        {
            _ringBuffer[_historyCount] = value;
            int idx = _sortedValues.AsSpan(0, _historyCount).BinarySearch(value);
            if (idx < 0) idx = ~idx;
            if (idx < _historyCount)
                Array.Copy(_sortedValues, idx, _sortedValues, idx + 1, _historyCount - idx);
            _sortedValues[idx] = value;
            _historyCount++;
        }

        if (_historyCount < 20)
            return;

        var values = _sortedValues.AsSpan(0, _historyCount);

        // Values are sorted, so distances from the median form two monotonic runs expanding outward.
        int mid = values.Length / 2;
        double median = values[mid];
        int left = mid - 1;
        int right = mid + 1;
        double mad = 0.0;
        for (int k = 0; k < mid; k++)
        {
            if (left < 0)
            {
                mad = values[right++] - median;
            }
            else if (right >= values.Length)
            {
                mad = median - values[left--];
            }
            else
            {
                double dl = median - values[left];
                double dr = values[right] - median;
                if (dl <= dr)
                {
                    mad = dl;
                    left--;
                }
                else
                {
                    mad = dr;
                    right++;
                }
            }
        }

        double adaptiveThreshold = median + 3.0 * mad;

        double minThreshold = _baseThreshold * 0.5;
        double maxThreshold = _baseThreshold * 3.0;

        _currentThreshold = Math.Max(minThreshold, Math.Min(maxThreshold, adaptiveThreshold));
        _thresholdUpdates++;
    }

    public void ResetPairCache()
    {
        lock (_syncLock)
        {
            _cachedLeftKey = 0;
            _cachedRightKey = 0;
        }
    }

    public (bool isCorrupted, double metricValue, double thresholdUsed) IsCorrupted(Mat frame)
    {
        // Decoded capture files share one detector across frames.
        lock (_syncLock)
        {
            double metricValue = CalculateRowPatternConsistency(frame);
            UpdateAdaptiveThreshold(metricValue);
            return (metricValue > _currentThreshold, metricValue, _currentThreshold);
        }
    }

    public (bool isCorrupted, double metricValue, double thresholdUsed) IsCorruptedPair(Mat leftFrame, Mat rightFrame)
    {
        return IsCorruptedPair(leftFrame, rightFrame, 0, 0);
    }

    public (bool isCorrupted, double metricValue, double thresholdUsed) IsCorruptedPair(
        Mat leftFrame,
        Mat rightFrame,
        long leftKey,
        long rightKey)
    {
        lock (_syncLock)
        {
            double metricValue = CalculateRowPatternConsistencyPair(leftFrame, rightFrame, leftKey, rightKey);
            UpdateAdaptiveThreshold(metricValue);
            return (metricValue > _currentThreshold, metricValue, _currentThreshold);
        }
    }

    public void Dispose()
    {
        lock (_syncLock)
        {
            _cachedLeftKey = 0;
            _cachedRightKey = 0;
            _gray?.Dispose();
            _gray = null;
            _grayRight?.Dispose();
            _grayRight = null;
            _normalized?.Dispose();
            _normalized = null;
            _rowMeans?.Dispose();
            _rowMeans = null;
        }
    }

    public CorruptionResult ProcessFramePair(Mat leftFrame, Mat rightFrame)
    {
        _totalFrames++;

        var (leftCorrupted, leftValue, leftThreshold) = IsCorrupted(leftFrame);
        var (rightCorrupted, rightValue, rightThreshold) = IsCorrupted(rightFrame);

        if (leftCorrupted)
            _detectedCorruptedLeft++;
        if (rightCorrupted)
            _detectedCorruptedRight++;

        return new CorruptionResult
        {
            LeftCorrupted = leftCorrupted,
            RightCorrupted = rightCorrupted,
            LeftValue = leftValue,
            RightValue = rightValue,
            LeftThreshold = leftThreshold,
            RightThreshold = rightThreshold
        };
    }

    public DetectionStats GetStats()
    {
        return new DetectionStats
        {
            TotalFrames = _totalFrames,
            CorruptedLeft = _detectedCorruptedLeft,
            CorruptedRight = _detectedCorruptedRight,
            CorruptionRateLeft = _detectedCorruptedLeft / (double)Math.Max(1, _totalFrames),
            CorruptionRateRight = _detectedCorruptedRight / (double)Math.Max(1, _totalFrames),
            BaseThreshold = _baseThreshold,
            CurrentThreshold = _currentThreshold,
            ThresholdUpdates = _thresholdUpdates,
            AdaptiveEnabled = useAdaptive
        };
    }
}
