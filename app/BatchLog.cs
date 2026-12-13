using System.IO;
using System.Text;
using System.Threading.Channels;

namespace DataEnhance;

// UI 只入队。一个后台写入者按序保存逐图记录，结束任务前等待最后一批落盘。
internal sealed class BatchLog
{
    private readonly Channel<string?> _lines = Channel.CreateUnbounded<string?>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly Task _drain;

    internal BatchLog(string path)
    {
        var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        _drain = Task.Run(async () =>
        {
            try
            {
                using (writer)
                {
                    await foreach (var line in _lines.Reader.ReadAllAsync())
                    {
                        if (line == null) writer.Flush();
                        else writer.WriteLine(line);
                    }
                }
            }
            finally { _lines.Writer.TryComplete(); }
        });
    }

    internal void Write(string line) => _lines.Writer.TryWrite(line);
    internal void Flush() => _lines.Writer.TryWrite(null);
    internal Task CompleteAsync()
    {
        _lines.Writer.TryComplete();
        return _drain;
    }
}
