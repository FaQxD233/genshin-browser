using System.Text;
using GenshinBrowser.Constants;

namespace GenshinBrowser.Services;

/// <summary>一个下载任务、一次组件升级的日志，任何线程都能写。太长时丢掉最早的。</summary>
public sealed class VideoLog
{
    private readonly object _lock = new();
    private readonly StringBuilder _text = new();

    public void Append(string line)
    {
        lock (_lock)
        {
            _text.AppendLine(line);
            if (_text.Length > AppConfig.Video.MaxLogLength)
            {
                // 一次多丢一些，免得之后每加一行都要搬
                _text.Remove(0, _text.Length - AppConfig.Video.MaxLogLength * 3 / 4);
            }
        }
    }

    public override string ToString()
    {
        lock (_lock)
        {
            return _text.ToString().TrimEnd();
        }
    }
}
