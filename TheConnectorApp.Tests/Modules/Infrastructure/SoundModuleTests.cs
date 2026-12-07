using System;
using System.Collections.Generic;
using System.IO;
using System.Media;
using TheConnectorApp;
using TheConnectorApp.Modules.Infrastructure;
using Xunit;

namespace TheConnectorApp.Tests.Modules.Infrastructure;

public class SoundModuleTests
{
    private static SoundModule CreateTestModule(out TestSoundPlayback playback)
    {
        playback = new TestSoundPlayback();
        return new SoundModule(playback.PlayDefault, playback.PlayCustom);
    }

    // Minimal valid 16-bit mono 44.1kHz silent WAV — 44 header bytes,
    // zero PCM data. SoundPlayer.Load() accepts this; any byte mutation
    // in the header makes Load() throw InvalidOperationException, which
    // is what TrySetChime traps and reports.
    private static readonly byte[] MinimalSilentWavBytes = new byte[]
    {
        0x52, 0x49, 0x46, 0x46,
        0x24, 0x00, 0x00, 0x00,
        0x57, 0x41, 0x56, 0x45,
        0x66, 0x6D, 0x74, 0x20,
        0x10, 0x00, 0x00, 0x00,
        0x01, 0x00,
        0x01, 0x00,
        0x44, 0xAC, 0x00, 0x00,
        0x88, 0x58, 0x01, 0x00,
        0x02, 0x00,
        0x10, 0x00,
        0x64, 0x61, 0x74, 0x61,
        0x00, 0x00, 0x00, 0x00,
    };

    private static string WriteTempWav()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(path, MinimalSilentWavBytes);
        return path;
    }

    [Fact]
    public void PingingToReady_PlaysAsterisk()
    {
        using var module = CreateTestModule(out var playback);
        module.OnPhaseTransitioned(ConnectionPhase.Pinging, ConnectionPhase.Ready);
        Assert.Single(playback.PlayedSounds);
        Assert.Equal("Asterisk", playback.PlayedSounds[0]);
    }

    [Fact]
    public void ConnectedToDisconnected_PlaysExclamation()
    {
        using var module = CreateTestModule(out var playback);
        module.OnPhaseTransitioned(ConnectionPhase.Connected, ConnectionPhase.Disconnected);
        Assert.Single(playback.PlayedSounds);
        Assert.Equal("Exclamation", playback.PlayedSounds[0]);
    }

    [Fact]
    public void ConnectedToRecovering_PlaysExclamation()
    {
        using var module = CreateTestModule(out var playback);
        module.OnPhaseTransitioned(ConnectionPhase.Connected, ConnectionPhase.Recovering);
        Assert.Single(playback.PlayedSounds);
        Assert.Equal("Exclamation", playback.PlayedSounds[0]);
    }

    [Fact]
    public void IdleToPinging_NoSound()
    {
        using var module = CreateTestModule(out var playback);
        module.OnPhaseTransitioned(ConnectionPhase.Idle, ConnectionPhase.Pinging);
        Assert.Empty(playback.PlayedSounds);
    }

    [Fact]
    public void ReadyToConnecting_NoSound()
    {
        using var module = CreateTestModule(out var playback);
        module.OnPhaseTransitioned(ConnectionPhase.Ready, ConnectionPhase.Connecting);
        Assert.Empty(playback.PlayedSounds);
    }

    [Fact]
    public void ConnectingToConnected_NoSound()
    {
        using var module = CreateTestModule(out var playback);
        module.OnPhaseTransitioned(ConnectionPhase.Connecting, ConnectionPhase.Connected);
        Assert.Empty(playback.PlayedSounds);
    }

    [Fact]
    public void RecoveringToConnected_PlaysAsterisk()
    {
        using var module = CreateTestModule(out var playback);
        module.OnPhaseTransitioned(ConnectionPhase.Recovering, ConnectionPhase.Connected);
        Assert.Single(playback.PlayedSounds);
        Assert.Equal("Asterisk", playback.PlayedSounds[0]);
    }

    [Fact]
    public void TrySetChime_ValidWav_LoadsAndPlaysCustom()
    {
        var path = WriteTempWav();
        try
        {
            using var module = CreateTestModule(out var playback);
            Assert.True(module.TrySetChime(ChimeSlot.Ready, path, out _));
            module.OnPhaseTransitioned(ConnectionPhase.Pinging, ConnectionPhase.Ready);
            Assert.Contains("CustomReady", playback.PlayedSounds);
            Assert.DoesNotContain("Asterisk", playback.PlayedSounds);
            var custom = Assert.Single(playback.CustomPlayers);
            Assert.Equal(ChimeSlot.Ready, custom.Slot);
            Assert.Equal(path, custom.Player.SoundLocation);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TrySetChime_UnknownSlot_RejectsWithoutLoadingPlayer()
    {
        var path = WriteTempWav();
        try
        {
            using var module = CreateTestModule(out var playback);

            Assert.False(module.TrySetChime((ChimeSlot)999, path, out var error));

            Assert.Equal("Unknown chime slot.", error);
            Assert.Empty(playback.CustomPlayers);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TrySetChime_WavBytesWithNonWavExtension_FailsExtensionCheck()
    {
        // Valid WAV bytes but wrong extension. Defense-in-depth: TrySetChime
        // must enforce .wav independently of the OpenFileDialog filter.
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.txt");
        File.WriteAllBytes(path, MinimalSilentWavBytes);
        try
        {
            using var module = CreateTestModule(out var playback);
            Assert.False(module.TrySetChime(ChimeSlot.Ready, path, out var err));
            Assert.Contains(".wav", err);
            module.OnPhaseTransitioned(ConnectionPhase.Pinging, ConnectionPhase.Ready);
            Assert.Contains("Asterisk", playback.PlayedSounds);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TrySetChime_InvalidHeaderBytesWithWavExtension_FailsLoad()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.wav");
        File.WriteAllBytes(path, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });
        try
        {
            using var module = CreateTestModule(out var playback);
            Assert.False(module.TrySetChime(ChimeSlot.Ready, path, out var err));
            Assert.NotEmpty(err);
            module.OnPhaseTransitioned(ConnectionPhase.Pinging, ConnectionPhase.Ready);
            Assert.Contains("Asterisk", playback.PlayedSounds);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void TrySetChime_MissingFile_PreservesPriorPlayer()
    {
        var goodPath = WriteTempWav();
        try
        {
            using var module = CreateTestModule(out var playback);
            Assert.True(module.TrySetChime(ChimeSlot.Ready, goodPath, out _));
            Assert.False(module.TrySetChime(ChimeSlot.Ready, @"C:\Does\Not\Exist.wav", out var err));
            Assert.NotEmpty(err);
            module.OnPhaseTransitioned(ConnectionPhase.Pinging, ConnectionPhase.Ready);
            Assert.Contains("CustomReady", playback.PlayedSounds);
        }
        finally { File.Delete(goodPath); }
    }

    [Fact]
    public void TrySetChime_EmptyPath_ClearsSlot()
    {
        var path = WriteTempWav();
        try
        {
            using var module = CreateTestModule(out var playback);
            Assert.True(module.TrySetChime(ChimeSlot.Ready, path, out _));
            Assert.True(module.TrySetChime(ChimeSlot.Ready, "", out _));
            module.OnPhaseTransitioned(ConnectionPhase.Pinging, ConnectionPhase.Ready);
            Assert.Contains("Asterisk", playback.PlayedSounds);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void UseDefaultForThisRun_ClearsCachedPlayer()
    {
        var path = WriteTempWav();
        try
        {
            using var module = CreateTestModule(out var playback);
            module.TrySetChime(ChimeSlot.Trouble, path, out _);
            module.UseDefaultForThisRun(ChimeSlot.Trouble);
            module.OnPhaseTransitioned(ConnectionPhase.Connected, ConnectionPhase.Disconnected);
            Assert.Contains("Exclamation", playback.PlayedSounds);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ClearChime_ResetsToDefault()
    {
        var path = WriteTempWav();
        try
        {
            using var module = CreateTestModule(out var playback);
            module.TrySetChime(ChimeSlot.Ready, path, out _);
            module.ClearChime(ChimeSlot.Ready);
            module.OnPhaseTransitioned(ConnectionPhase.Pinging, ConnectionPhase.Ready);
            Assert.Contains("Asterisk", playback.PlayedSounds);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PlayChime_TestButton_UsesRuntimePath()
    {
        var path = WriteTempWav();
        try
        {
            using var module = CreateTestModule(out var playback);
            module.TrySetChime(ChimeSlot.Ready, path, out _);
            module.PlayChime(ChimeSlot.Ready);
            Assert.Contains("CustomReady", playback.PlayedSounds);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void PlayChime_NoCustomLoaded_PlaysSystemDefault()
    {
        using var module = CreateTestModule(out var playback);
        module.PlayChime(ChimeSlot.Trouble);
        Assert.Contains("Exclamation", playback.PlayedSounds);
    }

    [Fact]
    public void PlayChime_WhenDefaultPlaybackThrows_DoesNotEscape()
    {
        using var module = new SoundModule(
            _ => throw new InvalidOperationException("audio unavailable"));

        var error = Record.Exception(() => module.PlayChime(ChimeSlot.Ready));

        Assert.Null(error);
    }

    [Fact]
    public void PlayChime_WhenCustomPlaybackThrows_DoesNotEscape()
    {
        var path = WriteTempWav();
        try
        {
            using var module = new SoundModule(
                _ => { },
                (_, _) => throw new InvalidOperationException("audio unavailable"));
            Assert.True(module.TrySetChime(ChimeSlot.Ready, path, out _));

            var error = Record.Exception(() => module.PlayChime(ChimeSlot.Ready));

            Assert.Null(error);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Dispose_ReleasesBothCustomSlotsAndIsIdempotent()
    {
        var readyPath = WriteTempWav();
        string? troublePath = null;
        try
        {
            troublePath = WriteTempWav();
            using var module = CreateTestModule(out var playback);
            Assert.True(module.TrySetChime(ChimeSlot.Ready, readyPath, out _));
            Assert.True(module.TrySetChime(ChimeSlot.Trouble, troublePath, out _));
            module.PlayChime(ChimeSlot.Ready);
            module.PlayChime(ChimeSlot.Trouble);

            Assert.Collection(
                playback.CustomPlayers,
                ready => Assert.Equal(ChimeSlot.Ready, ready.Slot),
                trouble => Assert.Equal(ChimeSlot.Trouble, trouble.Slot));
            var readyDisposed = false;
            var troubleDisposed = false;
            playback.CustomPlayers[0].Player.Disposed += (_, _) => readyDisposed = true;
            playback.CustomPlayers[1].Player.Disposed += (_, _) => troubleDisposed = true;
            playback.PlayedSounds.Clear();
            playback.CustomPlayers.Clear();

            module.Dispose();
            module.Dispose();

            Assert.True(readyDisposed);
            Assert.True(troubleDisposed);
            module.PlayChime(ChimeSlot.Ready);
            module.PlayChime(ChimeSlot.Trouble);

            Assert.Equal(new[] { "Asterisk", "Exclamation" }, playback.PlayedSounds);
            Assert.Empty(playback.CustomPlayers);
        }
        finally
        {
            File.Delete(readyPath);
            if (troublePath is not null)
            {
                File.Delete(troublePath);
            }
        }
    }

    private sealed class TestSoundPlayback
    {
        public List<string> PlayedSounds { get; } = new();
        public List<(ChimeSlot Slot, SoundPlayer Player)> CustomPlayers { get; } = new();

        public void PlayDefault(ChimeSlot slot)
        {
            PlayedSounds.Add(slot == ChimeSlot.Ready ? "Asterisk" : "Exclamation");
        }

        public void PlayCustom(ChimeSlot slot, SoundPlayer player)
        {
            CustomPlayers.Add((slot, player));
            PlayedSounds.Add(slot == ChimeSlot.Ready ? "CustomReady" : "CustomTrouble");
        }
    }
}
