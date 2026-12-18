using BotSharp.Abstraction.Repositories.Filters;
using BotSharp.Abstraction.Users;
using BotSharp.Abstraction.Users.Enums;
using BotSharp.Abstraction.Users.Models;
using BotSharp.Abstraction.Users.Settings;
using BotSharp.Abstraction.Utilities;
using BotSharp.OpenAPI.Controllers;
using BotSharp.OpenAPI.ViewModels.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace BotSharp.Core.UnitTests.Users;

/// <summary>
/// POST /user is anonymous and copies UserCreationModel.Role straight into the new account.
/// [BotSharpAuth] treats "admin" and "root" as administrators, so self-registration must not be
/// able to mint an administrative account once one already exists. First-run setup still needs
/// to be able to create the first administrator, so that one bootstrap case stays allowed.
/// </summary>
public class UserRegistrationRoleTests
{
    private readonly Mock<IUserService> _userService = new();

    private UserController BuildController(string? callerId)
    {
        var identity = callerId == null
            ? Mock.Of<IUserIdentity>()
            : Mock.Of<IUserIdentity>(x => x.Id == callerId);

        return new UserController(
            _userService.Object,
            Mock.Of<IServiceProvider>(),
            identity,
            new AccountSetting());
    }

    private void SetupAdmins(long count)
    {
        _userService
            .Setup(x => x.GetUsers(It.Is<UserFilter>(f =>
                f.Roles != null
                && f.Roles.Contains(UserRole.Admin)
                && f.Roles.Contains(UserRole.Root))))
            .ReturnsAsync(new PagedItems<User>
            {
                Count = count,
                Items = count > 0
                    ? [new User { Id = "admin-1", Role = UserRole.Admin }]
                    : []
            });
    }

    private void SetupCreateUser()
    {
        _userService
            .Setup(x => x.CreateUser(It.IsAny<User>()))
            .ReturnsAsync((User user) => user);
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("root")]
    [InlineData("ADMIN")]
    public async Task Anonymous_self_registration_cannot_request_an_admin_role_once_an_admin_exists(string role)
    {
        SetupAdmins(1);
        var controller = BuildController(callerId: null);

        var result = await controller.CreateUser(new UserCreationModel
        {
            UserName = "attacker",
            Password = "p@ssw0rd",
            Role = role
        });

        var rejected = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, rejected.StatusCode);
        _userService.Verify(x => x.CreateUser(It.IsAny<User>()), Times.Never);
    }

    [Fact]
    public async Task Authenticated_non_admin_cannot_self_register_an_admin_role_once_an_admin_exists()
    {
        SetupAdmins(1);
        _userService
            .Setup(x => x.IsAdminUser("user-1"))
            .ReturnsAsync((false, new User { Id = "user-1", Role = UserRole.User }));
        var controller = BuildController("user-1");

        var result = await controller.CreateUser(new UserCreationModel
        {
            UserName = "attacker",
            Password = "p@ssw0rd",
            Role = UserRole.Admin
        });

        var rejected = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, rejected.StatusCode);
        _userService.Verify(x => x.CreateUser(It.IsAny<User>()), Times.Never);
    }

    [Fact]
    public async Task Anonymous_can_still_create_the_first_admin_on_a_fresh_instance()
    {
        SetupAdmins(0);
        SetupCreateUser();
        var controller = BuildController(callerId: null);

        var result = await controller.CreateUser(new UserCreationModel
        {
            UserName = "admin",
            Password = "p@ssw0rd",
            Role = UserRole.Admin
        });

        var created = Assert.IsType<UserViewModel>(result.Value);
        Assert.Equal(UserRole.Admin, created.Role);
        _userService.Verify(x => x.CreateUser(It.Is<User>(u => u.Role == UserRole.Admin)), Times.Once);
    }

    [Fact]
    public async Task Existing_admin_can_create_another_admin_account()
    {
        SetupAdmins(1);
        SetupCreateUser();
        _userService
            .Setup(x => x.IsAdminUser("admin-1"))
            .ReturnsAsync((true, new User { Id = "admin-1", Role = UserRole.Admin }));
        var controller = BuildController("admin-1");

        var result = await controller.CreateUser(new UserCreationModel
        {
            UserName = "second-admin",
            Password = "p@ssw0rd",
            Role = UserRole.Admin
        });

        var created = Assert.IsType<UserViewModel>(result.Value);
        Assert.Equal(UserRole.Admin, created.Role);
        _userService.Verify(x => x.CreateUser(It.Is<User>(u => u.Role == UserRole.Admin)), Times.Once);
    }

    [Fact]
    public async Task Ordinary_self_registration_is_unchanged()
    {
        SetupCreateUser();
        var controller = BuildController(callerId: null);

        var result = await controller.CreateUser(new UserCreationModel
        {
            UserName = "new-user",
            Password = "p@ssw0rd",
            Role = UserRole.User
        });

        var created = Assert.IsType<UserViewModel>(result.Value);
        Assert.Equal(UserRole.User, created.Role);
        _userService.Verify(x => x.CreateUser(It.Is<User>(u => u.Role == UserRole.User)), Times.Once);
        _userService.Verify(x => x.GetUsers(It.IsAny<UserFilter>()), Times.Never);
    }
}
