using System.Windows.Controls;
using Balsoft.Hive.BDC.App.ViewModels;

namespace Balsoft.Hive.BDC.App.Pages;

/// <summary>SET UP > Users and roles (<see cref="UsersViewModel"/>); it loads each time the page opens.</summary>
public partial class UsersPage : UserControl
{
    private UsersViewModel? _model;

    public UsersPage() => InitializeComponent();

    public void Attach(UsersViewModel model)
    {
        _model = model;
        DataContext = model;
    }

    public Task OpenAsync() => _model?.LoadAsync() ?? Task.CompletedTask;
}