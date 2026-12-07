using System.Media;

namespace TheConnectorApp.Modules.Infrastructure;

internal enum ChimeSlot { Ready, Trouble }

internal sealed class SoundModule : IDisposable
{
    private readonly Action<ChimeSlot> _playDefault;
    private readonly Action<ChimeSlot, SoundPlayer> _playCustom;

    // Cached players for slots with a custom WAV loaded. Null = use system
    // default (SystemSounds.Asterisk / Exclamation) at runtime. Both are
    // assigned only by AssignSlot, which TrySetChime / ClearChime /
    // UseDefaultForThisRun all funnel through.
    private SoundPlayer? _readyPlayer;
    private SoundPlayer? _troublePlayer;

    public SoundModule(
        Action<ChimeSlot>? playDefault = null,
        Action<ChimeSlot, SoundPlayer>? playCustom = null)
    {
        _playDefault = playDefault ?? PlaySystemDefault;
        _playCustom = playCustom ?? PlayCustomSound;
    }

    public void OnPhaseTransitioned(ConnectionPhase from, ConnectionPhase to)
    {
        switch (to)
        {
            case ConnectionPhase.Ready:
                PlayReady();
                break;
            case ConnectionPhase.Connected when from == ConnectionPhase.Recovering:
                PlayReady();
                break;
            case ConnectionPhase.Disconnected:
            case ConnectionPhase.Recovering:
                PlayTrouble();
                break;
        }
    }

    // Tries to load a WAV into the given slot. Success → cached player
    // replaced; errorMessage = "". Empty/null path → slot cleared;
    // returns true. Failure (missing file, bad header, non-.wav
    // extension, any SoundPlayer.Load() exception) → existing cached
    // player UNCHANGED; errorMessage carries the reason.
    public bool TrySetChime(ChimeSlot slot, string? path, out string errorMessage)
    {
        errorMessage = "";
        if (slot is not ChimeSlot.Ready and not ChimeSlot.Trouble)
        {
            errorMessage = "Unknown chime slot.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(path))
        {
            AssignSlot(slot, null);
            return true;
        }
        // Defense-in-depth: enforce .wav extension here independently of the
        // OpenFileDialog filter. Persisted SettingsData can carry any string
        // (manual JSON edit, removed file), so the picker filter is not the
        // only line of defense — TrySetChime must reject non-.wav paths.
        if (!path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "Custom chime must be a .wav file.";
            return false;
        }
        SoundPlayer? player = null;
        try
        {
            // SoundPlayer.Load() buffers the file bytes but does NOT validate
            // the WAV header — a corrupt file would "load" silently and then
            // produce no sound at Play() time. Read the first 12 bytes and
            // require "RIFF????WAVE" so the spec's "bad header → fall back to
            // default" guarantee is real.
            using (var fs = File.OpenRead(path))
            {
                Span<byte> head = stackalloc byte[12];
                int read = fs.Read(head);
                if (read < 12
                    || head[0] != (byte)'R' || head[1] != (byte)'I' || head[2] != (byte)'F' || head[3] != (byte)'F'
                    || head[8] != (byte)'W' || head[9] != (byte)'A' || head[10] != (byte)'V' || head[11] != (byte)'E')
                {
                    errorMessage = "File is not a valid WAV (missing RIFF/WAVE header).";
                    return false;
                }
            }
            player = new SoundPlayer(path);
            // Synchronous load — reads WAV bytes into memory once. Runtime
            // Play() never touches disk, so a later NAS dropout or file
            // rename can't affect the ping/session pipeline.
            player.Load();
            AssignSlot(slot, player);
            player = null; // ownership transferred to the selected slot
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
        finally
        {
            player?.Dispose();
        }
    }

    // Clears the slot's cached player. Used by the [Clear] button in
    // Settings. Does NOT touch persisted SettingsData — Form1 is the
    // owner of that side-effect.
    public void ClearChime(ChimeSlot slot) => AssignSlot(slot, null);

    // Startup-only fallback. Same effect as ClearChime, but named
    // separately to make the intent explicit at the call site: "this
    // slot's persisted path failed to load this run; use the system
    // default for now and warn the user, but keep the persisted path
    // so next launch retries it."
    public void UseDefaultForThisRun(ChimeSlot slot) => AssignSlot(slot, null);

    // Test-button entry point. Same code path as a real phase
    // transition: a loaded slot plays the cached WAV; an unloaded
    // slot plays the matching SystemSound. Wrapped in SafePlay so a
    // Test click can never throw past the UI handler.
    public void PlayChime(ChimeSlot slot)
    {
        switch (slot)
        {
            case ChimeSlot.Ready:   PlayReady();   break;
            case ChimeSlot.Trouble: PlayTrouble(); break;
        }
    }

    private void AssignSlot(ChimeSlot slot, SoundPlayer? player)
    {
        // Dispose the prior SoundPlayer so repeated Change/Clear cycles
        // don't leak the underlying audio handle. SoundPlayer implements
        // IDisposable via Component; calling Dispose on a null is fine.
        switch (slot)
        {
            case ChimeSlot.Ready:
                _readyPlayer?.Dispose();
                _readyPlayer = player;
                break;
            case ChimeSlot.Trouble:
                _troublePlayer?.Dispose();
                _troublePlayer = player;
                break;
        }
    }

    private void PlayReady()
    {
        var player = _readyPlayer;
        if (player is not null) SafePlay(() => _playCustom(ChimeSlot.Ready, player));
        else                    SafePlay(() => _playDefault(ChimeSlot.Ready));
    }

    private void PlayTrouble()
    {
        var player = _troublePlayer;
        if (player is not null) SafePlay(() => _playCustom(ChimeSlot.Trouble, player));
        else                    SafePlay(() => _playDefault(ChimeSlot.Trouble));
    }

    private static void PlaySystemDefault(ChimeSlot slot)
    {
        switch (slot)
        {
            case ChimeSlot.Ready:   SystemSounds.Asterisk.Play();    break;
            case ChimeSlot.Trouble: SystemSounds.Exclamation.Play(); break;
        }
    }

    private static void PlayCustomSound(ChimeSlot _, SoundPlayer player) => player.Play();

    private static void SafePlay(Action play)
    {
        try { play(); }
        catch { /* swallow — audio failures are non-critical */ }
    }

    public void Dispose()
    {
        AssignSlot(ChimeSlot.Ready, null);
        AssignSlot(ChimeSlot.Trouble, null);
    }
}
