using System.Windows.Controls;
using Balsoft.Hive.BDC.App.ViewModels;

namespace Balsoft.Hive.BDC.App.Pages;

/// <summary>SET UP > Layout (<see cref="LayoutViewModel"/>); it loads each time the page opens.</summary>
public partial class LayoutPage : UserControl
{
    private LayoutViewModel? _model;

    public LayoutPage() => InitializeComponent();

    public void Attach(LayoutViewModel model)
    {
        _model = model;
        DataContext = model;
    }

    public Task OpenAsync() => _model?.LoadAsync() ?? Task.CompletedTask;
}