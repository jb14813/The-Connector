using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;

namespace TheConnectorApp.Tests;

internal sealed class ObservableFakeTimeProvider : FakeTimeProvider
{
    private int _timerRegistrations;
    private readonly object _timerGate = new();
    private readonly List<TimeSpan> _timerDueTimes = new();

    public int TimerRegistrations => Volatile.Read(ref _timerRegistrations);

    public override ITimer CreateTimer(
        TimerCallback callback,
        object? state,
        TimeSpan dueTime,
        TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        lock (_timerGate)
        {
            _timerDueTimes.Add(dueTime);
            Volatile.Write(ref _timerRegistrations, _timerDueTimes.Count);
        }
        return timer;
    }

    public TimeSpan GetTimerDueTime(int registrationNumber)
    {
        lock (_timerGate)
        {
            if (registrationNumber < 1 || registrationNumber > _timerDueTimes.Count)
                throw new ArgumentOutOfRangeException(nameof(registrationNumber));
            return _timerDueTimes[registrationNumber - 1];
        }
    }

    public async Task WaitForTimerRegistrationAsync(int expectedCount, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (TimerRegistrations >= expectedCount) return;
            await Task.Delay(10);
        }

        throw new TimeoutException(
            $"Expected at least {expectedCount} fake timer registrations within {timeout}; observed {TimerRegistrations}.");
    }
}
