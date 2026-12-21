using System.Security.Cryptography;
using Enkrateia.Core.Abstractions;
using Enkrateia.Core.Crypto;
using Enkrateia.Core.Models;
using Enkrateia.Core.Scheduling;
using Xunit;

namespace Enkrateia.Tests;

internal sealed class FakeMonotonicClock : IMonotonicClock
{
    public long ElapsedMilliseconds { get; set; } = 100_000L;
    public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    public void AdvanceMonotonic(TimeSpan delta)
    {
        ElapsedMilliseconds += (long)delta.TotalMilliseconds;
        UtcNow = UtcNow.Add(delta);
    }

    public void SimulateHardPcReboot(long postBootTickMs = 5_000L)
    {
        ElapsedMilliseconds = postBootTickMs;
        UtcNow = UtcNow.AddMinutes(2);
    }
}

public sealed class RotatingLockoutAndTimerTests
{
    [Fact]
    public void RotatingLockoutEngine_RotatesEveryTenMinutes_AndRejectsGuessesInConstantTime()
    {
        using var engine = new RotatingLockoutEngine(TimeSpan.FromMinutes(10));
        Guid sessionId = Guid.NewGuid();

        LockoutStatus initial = engine.Engage(sessionId, TimeSpan.Zero);
        Assert.True(initial.IsLocked);
        Assert.Equal(1, initial.RotationIndex);
        Assert.Equal(TimeSpan.FromMinutes(10), initial.NextRotationIn);
        Assert.Equal(32, initial.PasscodeSalt.Length);
        Assert.Equal(32, initial.PasscodeSaltedSha256.Length);
        Assert.False(engine.VerifyPasscode("user-guess-1234"));

        // At 9m 59s -> no rotation yet
        bool rotatedBeforeDue = engine.AdvanceAndRotateIfDue(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59), out LockoutStatus beforeStatus);
        Assert.False(rotatedBeforeDue);
        Assert.Equal(1, beforeStatus.RotationIndex);
        Assert.Equal(initial.PasscodeSaltedSha256, beforeStatus.PasscodeSaltedSha256);

        // At 10m 00s -> automatic CSPRNG passcode rotation & overwrite
        bool rotatedAtTenMin = engine.AdvanceAndRotateIfDue(TimeSpan.FromMinutes(10), out LockoutStatus rotatedStatus);
        Assert.True(rotatedAtTenMin);
        Assert.Equal(2, rotatedStatus.RotationIndex);
        Assert.Equal(TimeSpan.FromMinutes(10), rotatedStatus.NextRotationIn);
        Assert.NotEqual(initial.PasscodeSaltedSha256, rotatedStatus.PasscodeSaltedSha256);
        Assert.NotEqual(initial.PasscodeSalt, rotatedStatus.PasscodeSalt);

        // Natural completion releases lockout cleanly
        engine.ReleaseOnNaturalCompletion();
        Assert.False(engine.IsLocked);
    }

    [Fact]
    public void MonotonicSessionTimer_IgnoresSystemWallClockForwardManipulation()
    {
        var clock = new FakeMonotonicClock();
        var protector = new InMemoryCheckpointKeyProtector();
        var timer = new MonotonicSessionTimer(clock, protector);
        SessionPlan plan = SessionPlan.CreateCyclic(TimeSpan.FromMinutes(90), TimeSpan.FromMinutes(20), cycles: 1);

        timer.StartNew(Guid.NewGuid(), plan);

        // User moves Windows Date/Time forward by +12 hours while only 30 seconds of monotonic uptime passed!
        clock.UtcNow = clock.UtcNow.AddHours(12);
        clock.ElapsedMilliseconds += 30_000L;

        Assert.Equal(TimeSpan.FromSeconds(30), timer.GetElapsed());
    }

    [Fact]
    public void MonotonicSessionTimer_EncryptedCheckpoint_SurvivesHardReboot_AndDetectsTampering()
    {
        var clock = new FakeMonotonicClock { ElapsedMilliseconds = 500_000L };
        var sharedProtector = new InMemoryCheckpointKeyProtector();
        var timerBeforeReboot = new MonotonicSessionTimer(clock, sharedProtector);
        SessionPlan plan = SessionPlan.CreateCyclic(TimeSpan.FromMinutes(90), TimeSpan.FromMinutes(20), cycles: 2);
        Guid sessionId = Guid.NewGuid();

        timerBeforeReboot.StartNew(sessionId, plan);
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(37));

        EncryptedSessionCheckpoint checkpoint = timerBeforeReboot.CreateEncryptedCheckpoint(
            EnforcementState.StudyLocked,
            graceStartedAtElapsed: null,
            lockoutRotationIndex: 4);

        // Simulate hard PC reboot (Environment.TickCount64 resets back near zero: 4,000 ms)
        clock.SimulateHardPcReboot(postBootTickMs: 4_000L);

        var timerAfterReboot = new MonotonicSessionTimer(clock, sharedProtector);
        SessionCheckpointPayload restored = timerAfterReboot.ResumeFromEncryptedCheckpoint(checkpoint);

        Assert.Equal(sessionId, restored.SessionId);
        Assert.Equal(TimeSpan.FromMinutes(37), timerAfterReboot.GetElapsed());

        // Advance 13 more minutes after reboot -> total monotonic elapsed must be 50 minutes
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(13));
        Assert.Equal(TimeSpan.FromMinutes(50), timerAfterReboot.GetElapsed());

        // Flipping 1 bit in ciphertext must fail AES-256-GCM authentication tag check
        byte[] tamperedCiphertext = (byte[])checkpoint.Ciphertext.Clone();
        tamperedCiphertext[0] ^= 0xFF;
        EncryptedSessionCheckpoint tampered = checkpoint with { Ciphertext = tamperedCiphertext };

        Assert.ThrowsAny<CryptographicException>(() =>
            new MonotonicSessionTimer(clock, sharedProtector).ResumeFromEncryptedCheckpoint(tampered));
    }
}
