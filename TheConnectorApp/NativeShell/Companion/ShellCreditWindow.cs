using System.IO;

namespace TheConnectorApp.NativeShell.Companion;

internal readonly record struct ShellOutputReservation
{
    internal ShellOutputReservation(object owner, ulong sequence, int units)
        => (Owner, Sequence, ReservedUnits) = (owner, sequence, units);
    internal object? Owner { get; }
    internal ulong Sequence { get; }
    public int ReservedUnits { get; }
}

// One ledger spans every output layer. Committed entries retire only at an
// acknowledged cumulative frame boundary, never at queue/write completion.
internal sealed class ShellCreditWindow
{
    private readonly object _gate = new();
    private readonly int _maxUnits;
    private readonly int _maxFrames;
    private readonly Queue<(ulong End, int Units)> _frames = new();
    private ShellOutputReservation? _pending;
    private int _units;
    private ulong _sequence;
    private ulong _sent;
    private ulong _acknowledged;

    public ShellCreditWindow(int maxUnits = 32768, int maxFrames = 8)
    {
        if (maxUnits is < 1 or > 32768) throw new ArgumentOutOfRangeException(nameof(maxUnits));
        if (maxFrames is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(maxFrames));
        (_maxUnits, _maxFrames) = (maxUnits, maxFrames);
    }

    public bool TryReserve(int maximumUnits, out ShellOutputReservation reservation)
    {
        if (maximumUnits is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(maximumUnits));
        lock (_gate)
        {
            reservation = default;
            if (_pending is not null || _frames.Count >= _maxFrames || _units == _maxUnits) return false;
            if (_sequence == ulong.MaxValue) throw new InvalidDataException("Output reservation sequence exhausted.");
            reservation = new(this, ++_sequence, Math.Min(maximumUnits, _maxUnits - _units));
            _pending = reservation;
            return true;
        }
    }

    public ulong Commit(ShellOutputReservation reservation, int actualUnits)
    {
        lock (_gate)
        {
            Validate(reservation);
            if (actualUnits < 1 || actualUnits > reservation.ReservedUnits || (ulong)actualUnits > ulong.MaxValue - _sent)
                throw new InvalidDataException("Invalid output commit.");
            _sent += (ulong)actualUnits;
            _units += actualUnits;
            _frames.Enqueue((_sent, actualUnits));
            _pending = null;
            return _sent;
        }
    }

    public void Cancel(ShellOutputReservation reservation)
    {
        lock (_gate) { Validate(reservation); _pending = null; }
    }

    public void Acknowledge(ulong endOffset)
    {
        lock (_gate)
        {
            if (endOffset == _acknowledged) return;
            if (endOffset < _acknowledged || endOffset > _sent || !_frames.Any(frame => frame.End == endOffset))
                throw new InvalidDataException("Invalid output acknowledgment.");
            while (_frames.TryPeek(out var frame) && frame.End <= endOffset)
            {
                _frames.Dequeue();
                _units -= frame.Units;
            }
            _acknowledged = endOffset;
        }
    }

    private void Validate(ShellOutputReservation reservation)
    {
        if (!ReferenceEquals(reservation.Owner, this) || _pending != reservation)
            throw new InvalidDataException("Invalid output reservation.");
    }
}
