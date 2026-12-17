using System.Windows.Controls;
using Balsoft.Hive.BDC.App.ViewModels;

namespace Balsoft.Hive.BDC.App.Pages;

/// <summary>SET UP > Companies (<see cref="CompaniesViewModel"/>); it loads each time the page opens.</summary>
public partial class CompaniesPage : UserControl
{
    private CompaniesViewModel? _model;

    public CompaniesPage() => InitializeComponent();

    public void Attach(CompaniesViewModel model)
    {
        _model = model;
        DataContext = model;
    }

    public Task OpenAsync() => _model?.LoadAsync() ?? Task.CompletedTask;
}