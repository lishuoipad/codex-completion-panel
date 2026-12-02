using System.Windows.Media;

namespace CompletionPanel;

internal sealed class NotificationAudio(Action<string> report, Action<bool> setPlaying)
{
    private readonly Queue<Clip> pending = new();
    private MediaPlayer? player;
    private bool playingNotification;
    private double volume;

    public bool Repeat { get; set; }

    public double Volume
    {
        get => volume;
        set
        {
            volume = value;
            if (player is not null)
                player.Volume = value;
        }
    }

    public void Notify(string path)
    {
        if (Repeat && (playingNotification || pending.Count > 0))
            return;
        Enqueue(new Clip(path, IsNotification: true));
    }

    public void Preview(string path)
    {
        Stop();
        Enqueue(new Clip(path, IsNotification: false));
    }

    private void Enqueue(Clip clip)
    {
        pending.Enqueue(clip);
        if (player is null)
            PlayNext();
    }

    public void Stop()
    {
        pending.Clear();
        Release();
        setPlaying(false);
    }

    private void PlayNext()
    {
        if (!pending.TryDequeue(out var clip))
        {
            setPlaying(false);
            report("");
            return;
        }

        if (!System.IO.File.Exists(clip.Path))
        {
            Fail("音乐文件已移动或删除，请重新选择。");
            return;
        }

        var current = new MediaPlayer { Volume = volume };
        player = current;
        playingNotification = clip.IsNotification;
        current.MediaOpened += (_, _) =>
        {
            if (player == current)
            {
                report(Repeat && clip.IsNotification ? "循环播放中" : "正在播放");
            }
        };
        current.MediaEnded += (_, _) =>
        {
            if (player != current)
                return;

            Release();
            if (Repeat && clip.IsNotification)
            {
                pending.Clear();
                pending.Enqueue(clip);
            }
            PlayNext();
        };
        current.MediaFailed += (_, e) =>
        {
            if (player == current)
                Fail("无法播放音乐。请试用 MP3 或 WAV 文件。 " + e.ErrorException?.Message);
        };

        try
        {
            setPlaying(true);
            report("正在打开音乐…");
            current.Open(new Uri(clip.Path, UriKind.Absolute));
            current.Play();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or UriFormatException)
        {
            Fail("无法打开音乐。 " + e.Message);
        }
    }

    private void Fail(string message)
    {
        Stop();
        report(message);
    }

    private void Release()
    {
        var current = player;
        player = null;
        playingNotification = false;
        current?.Close();
    }

    private sealed record Clip(string Path, bool IsNotification);
}
