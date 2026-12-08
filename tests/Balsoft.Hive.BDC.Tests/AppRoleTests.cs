using Balsoft.Hive.BDC.Hosting;
using Balsoft.Hive.BDC.P2Plus;
using Xunit;

namespace Balsoft.Hive.BDC.Tests;

/// <summary>The four business app roles as bundles of the permission values; the old values keep working.</summary>
public sealed class AppRoleTests
{
    [Theory]
    [InlineData(AppRoles.FinanceUser, EditorRoles.Read, true)]
    [InlineData(AppRoles.FinanceUser, EditorRoles.Write, true)]
    [InlineData(AppRoles.FinanceUser, EditorRoles.Issue, false)]
    [InlineData(AppRoles.FinanceUser, EditorRoles.EditIssued, false)]
    [InlineData(AppRoles.FinanceUser, EditorRoles.ManageCompanies, false)]
    [InlineData(AppRoles.FinanceManager, EditorRoles.Issue, true)]
    [InlineData(AppRoles.FinanceManager, EditorRoles.EditIssued, true)]
    [InlineData(AppRoles.FinanceManager, EditorRoles.ManageCompanies, false)]
    [InlineData(ApiRoles.Viewer, EditorRoles.Read, true)]
    [InlineData(ApiRoles.Viewer, EditorRoles.Write, false)]
    [InlineData(ApiRoles.Administrator, EditorRoles.ManageCompanies, true)]
    [InlineData(ApiRoles.Administrator, EditorRoles.EditIssued, true)]
    public void EachBusinessRoleCarriesItsInvoicePermissions(string role, string permission, bool allowed)
        => Assert.Equal(allowed, EditorRoles.Allows(permission, "someone", [role], null));

    [Theory]
    [InlineData(AppRoles.FinanceUser, ApiRoles.Viewer, true)]
    [InlineData(AppRoles.FinanceUser, ApiRoles.Operator, false)]
    [InlineData(AppRoles.FinanceManager, ApiRoles.Operator, true)]
    [InlineData(AppRoles.FinanceManager, ApiRoles.Administrator, false)]
    [InlineData(ApiRoles.Viewer, ApiRoles.Operator, false)]
    [InlineData(ApiRoles.Administrator, ApiRoles.Administrator, true)]
    public void EachBusinessRoleCarriesItsInstancePermissions(string role, string needed, bool allowed)
        => Assert.Equal(allowed, ApiRoles.Allows([role], needed));

    [Fact]
    public void TheEightPermissionValuesInATokenStillCount()
    {
        Assert.True(EditorRoles.Allows(EditorRoles.Issue, "x", [EditorRoles.Issue], null));
        Assert.True(ApiRoles.Allows([ApiRoles.Operator], ApiRoles.Operator));
        Assert.Equal([EditorRoles.Read, EditorRoles.Issue], AppRoles.Expand([EditorRoles.Read, EditorRoles.Issue]));
    }

    [Fact]
    public void InLocalModeAPersonListedUnderABusinessRoleGetsItsBundle()
    {
        var local = new Dictionary<string, List<string>> { [AppRoles.FinanceManager] = ["DOMAIN\\boss"], [EditorRoles.Issue] = ["DOMAIN\\other"] };
        Assert.True(EditorRoles.Allows(EditorRoles.Issue, "DOMAIN\\boss", null, local));
        Assert.True(EditorRoles.Allows(EditorRoles.EditIssued, "DOMAIN\\boss", null, local));
        Assert.False(EditorRoles.Allows(EditorRoles.Issue, "DOMAIN\\clerk", null, local));
    }

    [Fact]
    public void TheWizardListsTheFourRolesForIt()
        => Assert.Equal(["Administrator", "FinanceManager", "FinanceUser", "Viewer"], AppRoles.ForIt.Select(r => r.Value).ToArray());
}
