using Enkrateia.Core.Models;

namespace Enkrateia.Core.Scheduling;

public enum DormancyPhase
{
    Active = 0,
    Dormant = 1,
    GatePending = 2,
    SkipWindowActive = 3
}

public readonly record struct DormancyTickResult(
    DormancyPhase Phase,
    bool ShouldShowWakeUpGate,
    TimeSpan SkipRemaining);

/// <summary>
/// OS-agnostic precision dormancy &amp; wake-up intentionality state tracker.
/// Only operates in IDLE (never interrupts an active Study, Work, Gaming, Break, or Valorant Grace session).
/// </summary>
public sealed class DormancyStateTracker
{
    public const int DefaultDormancyThresholdMinutes = 45;
    public const int MinCustomThresholdMinutes = 15;
    public const int MaxCustomThresholdMinutes = 720; // 12 hours
    public const int MinSkipMinutes = 15;
    public const int MaxSkipMinutes = 60;
    public const string DormancyThresholdSettingKey = "wakeup_dormancy_minutes";
    public const string WakeUpGateSettingsJsonKey = "wakeup_gate_settings_json";

    private static readonly TimeSpan FirstInputWakeCeiling = TimeSpan.FromSeconds(5);

    private readonly object _sync = new();
    private DormancyPhase _phase = DormancyPhase.Active;
    private int _thresholdMinutes = DefaultDormancyThresholdMinutes;
    private bool _triggerOnStartup = true;
    private bool _triggerOnSleepResume = true;
    private bool _triggerOnInactivity = true;
    private bool _pauseIdleDuringMediaPlayback = true;
    private DateTimeOffset? _awayStartedUtc;
    private DateTimeOffset? _skipExpiresUtc;

    public int DormancyThresholdMinutes
    {
        get { lock (_sync) return _thresholdMinutes; }
        set
        {
            lock (_sync)
            {
                _thresholdMinutes = value <= 0 ? 0 : Math.Clamp(value, 1, MaxCustomThresholdMinutes);
                if (_thresholdMinutes == 0)
                {
                    _phase = DormancyPhase.Active;
                    _skipExpiresUtc = null;
                    _awayStartedUtc = null;
                }
            }
        }
    }

    public WakeUpGateSettings Settings
    {
        get
        {
            lock (_sync)
            {
                return new WakeUpGateSettings(
                    InactivityThresholdMinutes: _thresholdMinutes,
                    TriggerOnStartup: _triggerOnStartup,
                    TriggerOnSleepResume: _triggerOnSleepResume,
                    TriggerOnInactivity: _triggerOnInactivity,
                    PauseIdleDuringMediaPlayback: _pauseIdleDuringMediaPlayback);
            }
        }
    }

    public void ApplySettings(WakeUpGateSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_sync)
        {
            _thresholdMinutes = settings.InactivityThresholdMinutes <= 0
                ? 0
                : Math.Clamp(settings.InactivityThresholdMinutes, 1, MaxCustomThresholdMinutes);
            _triggerOnStartup = settings.TriggerOnStartup;
            _triggerOnSleepResume = settings.TriggerOnSleepResume;
            _triggerOnInactivity = settings.TriggerOnInactivity;
            _pauseIdleDuringMediaPlayback = settings.PauseIdleDuringMediaPlayback;

            if (_thresholdMinutes == 0 && !_triggerOnStartup && !_triggerOnSleepResume)
            {
                _phase = DormancyPhase.Active;
                _skipExpiresUtc = null;
                _awayStartedUtc = null;
            }
        }
    }

    public DormancyPhase CurrentPhase
    {
        get { lock (_sync) return _phase; }
    }

    /// <summary>
    /// Evaluates one periodic sample (typically every 1 second) from GetLastInputInfo + current enforcement state.
    /// </summary>
    public DormancyTickResult EvaluateSample(
        TimeSpan userIdleDuration,
        EnforcementState currentEnforcementState,
        DateTimeOffset utcNow,
        bool isMediaPlaying = false)
    {
        lock (_sync)
        {
            // Never interrupt an active locked/break/gaming/grace session
            if (currentEnforcementState != EnforcementState.Idle)
            {
                _phase = DormancyPhase.Active;
                _skipExpiresUtc = null;
                _awayStartedUtc = null;
                return new DormancyTickResult(_phase, false, TimeSpan.Zero);
            }

            if (_phase == DormancyPhase.SkipWindowActive)
            {
                if (_skipExpiresUtc.HasValue && utcNow >= _skipExpiresUtc.Value)
                {
                    // Skip timer expired while still IDLE -> re-trigger Wake-Up Intent Gate!
                    _phase = DormancyPhase.GatePending;
                    _skipExpiresUtc = null;
                    return new DormancyTickResult(_phase, ShouldShowWakeUpGate: true, TimeSpan.Zero);
                }

                TimeSpan remaining = _skipExpiresUtc.HasValue
                    ? _skipExpiresUtc.Value - utcNow
                    : TimeSpan.Zero;
                if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
                return new DormancyTickResult(_phase, false, remaining);
            }

            if (_phase == DormancyPhase.GatePending)
            {
                // Gate is already displayed / awaiting user choice
                return new DormancyTickResult(_phase, false, TimeSpan.Zero);
            }

            if (!_triggerOnInactivity || _thresholdMinutes <= 0)
            {
                _phase = DormancyPhase.Active;
                return new DormancyTickResult(_phase, false, TimeSpan.Zero);
            }

            // Smart Media / Lecture Guard: pause idle transition while audio/video is actively playing
            if (_pauseIdleDuringMediaPlayback && isMediaPlaying)
            {
                if (_phase == DormancyPhase.Dormant)
                {
                    _phase = DormancyPhase.Active;
                }
                return new DormancyTickResult(_phase, false, TimeSpan.Zero);
            }

            TimeSpan threshold = TimeSpan.FromMinutes(_thresholdMinutes);

            if (_phase == DormancyPhase.Active)
            {
                if (userIdleDuration >= threshold)
                {
                    _phase = DormancyPhase.Dormant;
                }
                return new DormancyTickResult(_phase, false, TimeSpan.Zero);
            }

            // _phase == DormancyPhase.Dormant: trigger immediately on the very first mouse movement or keystroke!
            if (userIdleDuration < FirstInputWakeCeiling)
            {
                _phase = DormancyPhase.GatePending;
                return new DormancyTickResult(_phase, ShouldShowWakeUpGate: true, TimeSpan.Zero);
            }

            return new DormancyTickResult(_phase, false, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Evaluates whether the Wake-Up Intent Gate should appear immediately on fresh PC boot / user login.
    /// Triggers only in IDLE when TriggerOnStartup is enabled (and legacy threshold &gt; 0).
    /// </summary>
    public bool EvaluateStartupTrigger(EnforcementState currentEnforcementState)
    {
        lock (_sync)
        {
            if (currentEnforcementState != EnforcementState.Idle || !_triggerOnStartup || _thresholdMinutes <= 0)
            {
                return false;
            }

            if (_phase == DormancyPhase.GatePending)
            {
                return false;
            }

            _phase = DormancyPhase.GatePending;
            _skipExpiresUtc = null;
            _awayStartedUtc = null;
            return true;
        }
    }

    /// <summary>
    /// Evaluates a periodic sample plus wall-clock vs monotonic-clock drift to detect OS sleep/suspend resume
    /// cleanly on both Windows and Linux (even when OS power events are unavailable).
    /// </summary>
    public DormancyTickResult EvaluateSampleWithWallJump(
        TimeSpan userIdleDuration,
        TimeSpan wallClockElapsedSinceLastTick,
        TimeSpan monotonicElapsedSinceLastTick,
        EnforcementState currentEnforcementState,
        DateTimeOffset utcNow,
        bool isMediaPlaying = false)
    {
        lock (_sync)
        {
            if (currentEnforcementState == EnforcementState.Idle && _triggerOnSleepResume && _thresholdMinutes > 0)
            {
                TimeSpan sleepGap = wallClockElapsedSinceLastTick - monotonicElapsedSinceLastTick;
                if (sleepGap >= TimeSpan.FromMinutes(_thresholdMinutes) && _phase != DormancyPhase.GatePending)
                {
                    _phase = DormancyPhase.GatePending;
                    _skipExpiresUtc = null;
                    _awayStartedUtc = null;
                    return new DormancyTickResult(_phase, ShouldShowWakeUpGate: true, TimeSpan.Zero);
                }
            }
        }

        return EvaluateSample(userIdleDuration, currentEnforcementState, utcNow, isMediaPlaying);
    }

    /// <summary>
    /// Called when Windows suspends or the user locks their workstation.
    /// </summary>
    public void OnSystemSuspendOrLock(DateTimeOffset utcNow)
    {
        lock (_sync)
        {
            _awayStartedUtc ??= utcNow;
        }
    }

    /// <summary>
    /// Called when Windows resumes from sleep or the user unlocks their session.
    /// If away duration met or exceeded the threshold while IDLE (and TriggerOnSleepResume is enabled), returns true.
    /// </summary>
    public bool OnSystemResumeOrUnlock(EnforcementState currentEnforcementState, DateTimeOffset utcNow)
    {
        lock (_sync)
        {
            DateTimeOffset? awayStart = _awayStartedUtc;
            _awayStartedUtc = null;

            if (currentEnforcementState != EnforcementState.Idle || !_triggerOnSleepResume || _thresholdMinutes <= 0)
            {
                return false;
            }

            if (_phase == DormancyPhase.Dormant)
            {
                _phase = DormancyPhase.GatePending;
                return true;
            }

            if (awayStart.HasValue && (utcNow - awayStart.Value) >= TimeSpan.FromMinutes(_thresholdMinutes))
            {
                _phase = DormancyPhase.GatePending;
                _skipExpiresUtc = null;
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Called when the user selects Study, Work, or Timed Gaming from the Wake-Up Intent Gate.
    /// </summary>
    public void ConfirmSessionModeSelected()
    {
        lock (_sync)
        {
            _phase = DormancyPhase.Active;
            _skipExpiresUtc = null;
            _awayStartedUtc = null;
        }
    }

    /// <summary>
    /// Called when the user selects "Skip For Now (Temporary Free Use)".
    /// Strictly clamps duration between 15 and 60 minutes and returns the clamped minutes.
    /// </summary>
    public int ConfirmSkip(int requestedMinutes, DateTimeOffset utcNow)
    {
        int clamped = Math.Clamp(requestedMinutes, MinSkipMinutes, MaxSkipMinutes);
        lock (_sync)
        {
            _phase = DormancyPhase.SkipWindowActive;
            _skipExpiresUtc = utcNow.AddMinutes(clamped);
            _awayStartedUtc = null;
        }
        return clamped;
    }
}
