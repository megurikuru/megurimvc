using System.Reflection;
using Meguri.Controllers;
using Microsoft.AspNetCore.Mvc;

namespace Meguri.Tests {
    public class ExternalLoginDisabledTests {
        [Theory]
        [InlineData(typeof(AccountController), "ExternalLogin")]
        [InlineData(typeof(AccountController), "ExternalLoginCallback")]
        [InlineData(typeof(AccountController), "ExternalLoginConfirmation")]
        [InlineData(typeof(ManageController), "ExternalLogins")]
        [InlineData(typeof(ManageController), "LinkLogin")]
        [InlineData(typeof(ManageController), "LinkLoginCallback")]
        [InlineData(typeof(ManageController), "RemoveLogin")]
        public void ExternalLoginMethod_IsNotAnMvcAction(Type controllerType, string methodName) {
            var method = controllerType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(method);
            Assert.NotNull(method.GetCustomAttribute<NonActionAttribute>());
        }
    }
}
