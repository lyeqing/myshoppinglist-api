using Xunit;

namespace myshoppinglist_api.Tests;

public class IsolatedDatabaseScopeSafetyTests
{
    [Theory]
    [InlineData("Host=127.0.0.1;Database=MyShoppingList")]
    [InlineData("Host=localhost;Database=postgres")]
    [InlineData("Host=localhost;Database=MyShoppingListTestProd")]
    [InlineData("Host=localhost;Database=MyShoppingListTest;Database=MyShoppingList")]
    [InlineData("Host=example.invalid;Database=MyShoppingListSecurityTest")]
    [InlineData("Host=localhost,example.invalid;Database=MyShoppingListTest")]
    [InlineData("Host=localhost;Database=MyShoppingListTest;Options=-c search_path=public")]
    [InlineData("Host=localhost")]
    public void RejectsUnsafeSchemaTargetsBeforeOpeningConnection(string target)
    {
        Assert.Throws<InvalidOperationException>(() => IsolatedDatabaseScope.RequireDisposableTarget(target));
    }

    [Theory]
    [InlineData("127.0.0.1", "MyShoppingListSecurityTest")]
    [InlineData("localhost", "MyShoppingListTest")]
    public void AcceptsLocalDisposableTargets(string host, string database)
    {
        Assert.Equal(database, IsolatedDatabaseScope.RequireDisposableTarget($"Host={host};Database={database}"));
    }
}
