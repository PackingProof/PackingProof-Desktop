namespace ExpressPackingMonitoring.UI;

/// <summary>
/// 在没有界面消息循环的专用 STA 线程上执行 WPF 离屏渲染。
/// 调用方继续在当前同步上下文等待结果，渲染和文件写入不会占用 UI 线程。
/// </summary>
internal static class WpfStaThread
{
    internal static Task<T> RunAsync<T>(
        Func<T> action,
        string threadName)
    {
        ArgumentNullException.ThrowIfNull(action);
        var completion = new TaskCompletionSource<T>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var thread = new Thread(() =>
            {
                try
                {
                    completion.TrySetResult(action());
                }
                catch (Exception ex)
                {
                    completion.TrySetException(ex);
                }
            })
            {
                IsBackground = true,
                Name = threadName
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }

        return completion.Task;
    }
}
