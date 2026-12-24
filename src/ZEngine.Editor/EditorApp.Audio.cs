using System.Numerics;
using ZEngine.Audio;
using ZEngine.Core;
using ZEngine.Render;

namespace ZEngine.Editor;

// The sound of the open scene (docs/引擎内表现设计.md 24): silent while editing, on in play mode, and on while the person holds
// Alt after putting the listener somewhere in the picture.
public sealed partial class EditorApp
{
    // Measuring an automatic echo zone shoots rays at every mesh, so it waits until an edit is over.
    private const double AudioSettleSeconds = 0.5;

    private AudioScene _audioScene = AudioScene.Empty;
    private RegionAudio? _regionAudio;
    private int _audioVersion = -1;
    private double _audioDue = double.MaxValue;
    private Vector3? _listener;
    private (int, int, int, int, bool) _listenerShown;
    private string? _listenerText;

    /// <summary>Holds the sound (the feedback panel is open).</summary>
    public bool SoundPaused { get; set; }

    /// <summary>What the listener hears where it stands, for the icon in the picture; null without sound.</summary>
    internal string? ListenerText => Editor.Host.Audio != null && (Editor.IsPlaying || !_audioScene.IsEmpty) ? _listenerText : null;

    /// <summary>Where the person put the listener (Alt and click) until Alt is let go; else null: it is at the camera.</summary>
    internal Vector3? TemporaryListener => _listener;

    internal void PlaceListener(Vector3 position)
    {
        if (Editor.Host.Audio is not { } audio)
            return;
        _listener = position;
        UpdateListener(audio, 0f);
        audio.Play(Editor.Host.TestSound, 0, 0, new VoicePlacement(position + ListenerForward));
    }

    private Vector3 ListenerForward => MathUtil.ForwardFromYawPitch(_viewPose.Yaw, _viewPose.Pitch);

    private void UpdateAudio(float deltaSeconds)
    {
        if (Editor.Host.Audio is not { } audio)
            return;
        if (!_viewport.AltHeld)
            _listener = null;
        if (_audioVersion != Document.Version)
        {
            _audioVersion = Document.Version;
            _audioDue = _time + AudioSettleSeconds;
        }
        if (_time >= _audioDue && !_viewport.IsDragging && !Editor.IsPreviewing)
            ShowAudio(audio);
        if (_regionAudio?.Update(_listener ?? _viewPose.Position) == true)
            PlayHeard(audio);
        UpdateListener(audio, deltaSeconds);
        ShowListener(audio);
    }

    private void ShowAudio(AudioSystem audio)
    {
        _audioDue = double.MaxValue;
        _regionAudio = new RegionAudio(Document.Composed);
        _regionAudio.Update(_listener ?? _viewPose.Position);
        PlayHeard(audio);
    }

    private void PlayHeard(AudioSystem audio)
    {
        var scene = _regionAudio!.Heard;
        // With an automatic echo the walls count too.
        if (scene.Equals(_audioScene) && !scene.HasAutomaticEcho)
            return;
        _audioScene = scene;
        audio.SetScene(scene, new MeshRaycast(View.Scene));
    }

    private void UpdateListener(AudioSystem audio, float deltaSeconds)
    {
        var playing = _play.Session is { Paused: false };
        audio.SetPaused(SoundPaused || (!playing && _listener == null));
        audio.Update(_listener ?? _viewPose.Position, ListenerForward, MathUtil.ForwardFromYawPitch(_viewPose.Yaw, _viewPose.Pitch + MathF.PI * 0.5f), deltaSeconds);
    }

    // The text is made anew only when a number in it changes.
    private void ShowListener(AudioSystem audio)
    {
        var (reverb, echo) = (audio.Reverb, audio.Echo);
        var shown = (Percent(reverb.Wet), (int)MathF.Round(reverb.Decay * 10f), Percent(echo.Mix), (int)MathF.Round(echo.Delay * 100f), _listener != null);
        if (shown == _listenerShown && _listenerText != null)
            return;
        _listenerShown = shown;
        var place = _listener != null ? "听者在你点的地方，松开 Alt 回到相机" : "听者在相机的位置";
        var reverbText = shown.Item1 == 0 ? "没有混响" : $"混响 {shown.Item1}%，尾音 {reverb.Decay:0.0} 秒";
        var echoText = shown.Item3 == 0 ? "没有回声" : $"回声 {shown.Item3}%，每 {echo.Delay:0.00} 秒一次";
        _listenerText = $"{place}\n{reverbText}\n{echoText}\n按住 Alt 点画面：把听者放到那里试听";
    }

    private static int Percent(float value) => (int)MathF.Round(value * 100f);

    private sealed class MeshRaycast(Scene scene) : IAudioRaycast
    {
        public bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out float distance)
        {
            var hit = ScenePicker.Raycast(scene, origin, direction, out var found) && found.Distance <= maxDistance;
            distance = found.Distance;
            return hit;
        }
    }
}
