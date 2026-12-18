namespace Lat3ncyToolbox.CursorSizeHost;

/// <summary>
/// KDE Plasma 6 KWin-inspired geometric fold-ratio (L / B) + resampled turning-angle shake detector.
/// Pure logic, thread-confined to the RawInput STA actor thread, and 100% unit-testable.
/// </summary>
public sealed class ShakeDetector
{
    public struct Sample
    {
        public double X;
        public double Y;
        public long Tick;
    }

    public const int WindowMs = 580;
    public const int IdleResetMs = 260;
    public const double MinDiagonalPx = 65.0;
    public const double MaxDiagonalPx = 650.0;
    public const double MinPathPx = 280.0;
    public const double MinSpeedPxPerMs = 0.65;
    public const double MinFoldRatio = 3.35;
    public const double MinTurnAngleRad = 8.64;
    public const double AngleSegmentPx = 14.0;
    public const double MaxNetRatio = 0.45;
    public const double ContinueFoldRatio = 1.80;
    public const double ContinueTurnAngleRad = 3.0;
    public const double ContinuePathPx = 90.0;

    private readonly List<Sample> _samples = new(128);
    private double _curX;
    private double _curY;
    private long _lastMoveTick;
    private bool _hasMove;
    private bool _buttonHeld;

    public long MoveCount { get; private set; }
    public long Triggers { get; private set; }
    public double LastFold { get; private set; }
    public double LastTurnRad { get; private set; }
    public double LastPath { get; private set; }

    public void Reset()
    {
        _samples.Clear();
        _curX = 0;
        _curY = 0;
        _lastMoveTick = 0;
        _hasMove = false;
    }

    public bool ObserveDelta(double dx, double dy, long tickMs, bool buttonDown, bool alreadyEnlarged)
    {
        MoveCount++;
        if (buttonDown)
        {
            _buttonHeld = true;
            Reset();
            return false;
        }
        if (_buttonHeld)
            _buttonHeld = false;

        if (Math.Abs(dx) < 0.001 && Math.Abs(dy) < 0.001)
            return false;

        if (_hasMove && (tickMs - _lastMoveTick > IdleResetMs || tickMs < _lastMoveTick))
            Reset();

        if (!_hasMove)
        {
            _hasMove = true;
            _curX = 0;
            _curY = 0;
            _samples.Add(new Sample { X = 0, Y = 0, Tick = tickMs });
        }

        _curX += dx;
        _curY += dy;
        _lastMoveTick = tickMs;
        _samples.Add(new Sample { X = _curX, Y = _curY, Tick = tickMs });

        long cutoff = tickMs - WindowMs;
        int removeCount = 0;
        while (removeCount < _samples.Count - 1 && _samples[removeCount].Tick < cutoff)
            removeCount++;
        if (removeCount > 0)
            _samples.RemoveRange(0, removeCount);

        if (_samples.Count < 4) return false;

        double minX = _samples[0].X, maxX = _samples[0].X;
        double minY = _samples[0].Y, maxY = _samples[0].Y;
        double path = 0;
        for (int i = 1; i < _samples.Count; i++)
        {
            var a = _samples[i - 1];
            var b = _samples[i];
            path += double.Hypot(b.X - a.X, b.Y - a.Y);
            if (b.X < minX) minX = b.X;
            if (b.X > maxX) maxX = b.X;
            if (b.Y < minY) minY = b.Y;
            if (b.Y > maxY) maxY = b.Y;
        }

        double diag = double.Hypot(maxX - minX, maxY - minY);
        long spanMs = Math.Max(1, _samples[^1].Tick - _samples[0].Tick);
        double speed = path / spanMs;
        double fold = diag > 1e-6 ? path / diag : 0;
        double net = double.Hypot(_samples[^1].X - _samples[0].X, _samples[^1].Y - _samples[0].Y);
        double netRatio = path > 1e-6 ? net / path : 1.0;
        double turnRad = ComputeResampledTurnAngle();

        LastFold = fold;
        LastTurnRad = turnRad;
        LastPath = path;

        if (alreadyEnlarged)
        {
            if (path >= ContinuePathPx && (fold >= ContinueFoldRatio || turnRad >= ContinueTurnAngleRad))
                return true;
            return false;
        }

        if (diag < MinDiagonalPx || diag > MaxDiagonalPx) return false;
        if (path < MinPathPx || speed < MinSpeedPxPerMs) return false;
        if (netRatio > MaxNetRatio) return false;
        if (fold < MinFoldRatio && turnRad < MinTurnAngleRad) return false;

        Triggers++;
        return true;
    }

    private double ComputeResampledTurnAngle()
    {
        double total = 0;
        double lastX = _samples[0].X;
        double lastY = _samples[0].Y;
        bool hasPrevDir = false;
        double prevDx = 0, prevDy = 0;

        for (int i = 1; i < _samples.Count; i++)
        {
            double dx = _samples[i].X - lastX;
            double dy = _samples[i].Y - lastY;
            double len = double.Hypot(dx, dy);
            if (len < AngleSegmentPx) continue;

            double nx = dx / len;
            double ny = dy / len;
            if (hasPrevDir)
            {
                double dot = Math.Clamp(prevDx * nx + prevDy * ny, -1.0, 1.0);
                total += Math.Acos(dot);
            }
            prevDx = nx;
            prevDy = ny;
            hasPrevDir = true;
            lastX = _samples[i].X;
            lastY = _samples[i].Y;
        }
        return total;
    }
}
