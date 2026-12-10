using System.Collections.Concurrent;

namespace AutoGameApprication.Automation;

public sealed class ControllerService : IDisposable
{
    private readonly SwitchController _controller;
    private readonly BlockingCollection<IControllerCommand> _commands;
    private readonly CancellationTokenSource _stop = new();
    private Thread? _thread;

    public ControllerService(SwitchController controller, BlockingCollection<IControllerCommand> commands)
    {
        _controller = controller;
        _commands = commands;
    }

    public void Start()
    {
        if (_thread is not null)
        {
            throw new InvalidOperationException("ControllerServiceは既に開始されています。");
        }

        _controller.EnterAutomaticMode();
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "AutoGame-Controller"
        };
        _thread.Start();
    }

    private void Run()
    {
        try
        {
            foreach (IControllerCommand command in _commands.GetConsumingEnumerable(_stop.Token))
            {
                command.Execute(_controller, _stop.Token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            AppLog.Write($"Controllerスレッドエラー: {exception.Message}");
        }
        finally
        {
            try
            {
                _controller.ReleaseAutomaticInputs();
            }
            catch (Exception exception)
            {
                AppLog.Write($"入力解除エラー: {exception.Message}");
            }

            _controller.ExitAutomaticMode();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _commands.CompleteAdding();
        if (_thread is not null && _thread != Thread.CurrentThread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }

        while (_commands.TryTake(out _))
        {
        }

        _stop.Dispose();
    }
}
