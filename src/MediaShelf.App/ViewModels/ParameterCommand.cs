using System.Windows.Input;

namespace MediaShelf.App.ViewModels;

/// <summary>引数を決めたコマンド（キーの割り当てで、引数を取るコマンドを引数なしで呼ぶ）。</summary>
internal sealed class ParameterCommand(ICommand inner, object? parameter) : ICommand
{
    public event EventHandler? CanExecuteChanged
    {
        add => inner.CanExecuteChanged += value;
        remove => inner.CanExecuteChanged -= value;
    }

    public bool CanExecute(object? _) => inner.CanExecute(parameter);

    public void Execute(object? _) => inner.Execute(parameter);
}
