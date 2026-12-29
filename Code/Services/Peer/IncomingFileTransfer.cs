using System.IO;
using System.Threading.Channels;

namespace MonitorSwitch.Services;

/// 仅文件 worker 接触磁盘。协议每块确认后才允许下一块；队列满时拒绝违规发送，
/// 绝不在共享的网络读循环里等待磁盘或队列空间。
internal sealed class IncomingFileTransfer
{
    private readonly Channel<byte[]?> _queue = Channel.CreateBounded<byte[]?>(new BoundedChannelOptions(2)
    {
        SingleReader = true,
        SingleWriter = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private bool _ending;

    public IncomingFileTransfer(FileReceiveContext context, CancellationToken token,
        Func<CancellationToken, Task>? beforeWrite, Func<long, int, Task> acknowledge,
        Func<IReadOnlyList<string>, long, Task> committed, Action<Exception> failed)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var chunk in _queue.Reader.ReadAllAsync(token))
                {
                    token.ThrowIfCancellationRequested();
                    if (chunk is null)
                    {
                        var paths = context.Complete(token);
                        token.ThrowIfCancellationRequested();
                        await committed(paths, context.ReceivedBytes);
                        return;
                    }
                    if (beforeWrite is not null) await beforeWrite(token);
                    context.Write(chunk);
                    token.ThrowIfCancellationRequested();
                    await acknowledge(context.ReceivedBytes, context.Percent);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { if (!token.IsCancellationRequested) failed(ex); }
            finally { context.Dispose(); _queue.Writer.TryComplete(); }
        });
    }

    public void EnqueueChunk(byte[] payload)
    {
        if (_ending || payload.Length > 256 * 1024 || !_queue.Writer.TryWrite(payload))
            throw new InvalidDataException("文件数据未遵守逐块确认或超过接收队列容量。");
    }
    public void EnqueueEnd()
    {
        if (_ending || !_queue.Writer.TryWrite(null)) throw new InvalidDataException("重复或无效的文件结束帧。");
        _ending = true;
    }
    public void Stop() => _queue.Writer.TryComplete();
}
