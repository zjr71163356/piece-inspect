using System.Windows.Input;

namespace MotionVision;

public sealed class ActionCommand(Action execute, Func<bool>? allowed = null) : ICommand
{
    public bool CanExecute(object? parameter) => allowed?.Invoke() ?? true;
    public void Execute(object? parameter) => execute();
    public event EventHandler? CanExecuteChanged { add => CommandManager.RequerySuggested += value; remove => CommandManager.RequerySuggested -= value; }
}
