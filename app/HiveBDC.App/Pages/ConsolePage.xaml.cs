using System.Windows.Controls;
using Balsoft.Hive.BDC.App.ViewModels;

namespace Balsoft.Hive.BDC.App.Pages;

/// <summary>SET UP > Web console (<see cref="ConsoleViewModel"/>); it loads each time the page opens.</summary>
public partial class ConsolePage : UserControl
{
    private ConsoleViewModel? _model;

    public ConsolePage() => InitializeComponent();

    public void Attach(ConsoleViewModel model)
    {
        _model = model;
        DataContext = model;
    }

    public Task OpenAsync() => _model?.LoadAsync() ?? Task.CompletedTask;
}