using System.Reflection;
using BotSharp.Abstraction.Infrastructures.Attributes;
using BotSharp.Abstraction.Users;
using BotSharp.Abstraction.Users.Models;
using BotSharp.OpenAPI.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace BotSharp.Core.UnitTests.Users;

/// <summary>
/// UserController sits behind the class-level [Authorize] only. Listing every account (username,
/// email, phone, role) and disabling accounts are administrative actions, so both must carry the
/// same [BotSharpAuth] admin/root gate as their siblings GetUserDetails and UpdateUser.
/// </summary>
public class UserControllerAuthTests
{
    [Fact]
    public void GetUsers_requires_the_BotSharpAuth_admin_gate()
    {
        var method = typeof(UserController).GetMethod(nameof(UserController.GetUsers));

        Assert.NotNull(method);
        Assert.NotNull(method!.GetCustomAttribute<BotSharpAuthAttribute>());
    }

    [Fact]
    public void UpdateUsersIsDisable_requires_the_BotSharpAuth_admin_gate()
    {
        var method = typeof(UserController).GetMethod(nameof(UserController.UpdateUsersIsDisable));

        Assert.NotNull(method);
        Assert.NotNull(method!.GetCustomAttribute<BotSharpAuthAttribute>());
    }

    [Fact]
    public async Task BotSharpAuth_rejects_a_non_admin_caller()
    {
        var userService = new Mock<IUserService>();
        userService
            .Setup(x => x.IsAdminUser(It.IsAny<string>()))
            .ReturnsAsync((false, (User?)null));

        var context = BuildAuthorizationContext("user-1", userService.Object);

        await new BotSharpAuthAttribute().OnAuthorizationAsync(context);

        Assert.IsType<UnauthorizedResult>(context.Result);
    }

    [Fact]
    public async Task BotSharpAuth_admits_an_admin_caller()
    {
        var admin = new User { Id = "admin-1" };
        var userService = new Mock<IUserService>();
        userService
            .Setup(x => x.IsAdminUser("admin-1"))
            .ReturnsAsync((true, admin));

        var context = BuildAuthorizationContext("admin-1", userService.Object);

        await new BotSharpAuthAttribute().OnAuthorizationAsync(context);

        Assert.Null(context.Result);
    }

    private static AuthorizationFilterContext BuildAuthorizationContext(string userId, IUserService userService)
    {
        var services = new ServiceCollection()
            .AddSingleton(Mock.Of<IUserIdentity>(x => x.Id == userId))
            .AddSingleton(userService)
            .BuildServiceProvider();

        var actionContext = new ActionContext(
            new DefaultHttpContext { RequestServices = services },
            new RouteData(),
            new ActionDescriptor());

        return new AuthorizationFilterContext(actionContext, new List<IFilterMetadata>());
    }
}
