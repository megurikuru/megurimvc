using System.ComponentModel.DataAnnotations;
using Meguri.Validation;
using Meguri.ViewModels.Account;
using Microsoft.AspNetCore.Routing;

namespace Meguri.Tests {
    public class UserNamePolicyTests {
        [Theory]
        [InlineData("a")]
        [InlineData("123456789012345")]
        [InlineData("Alpha_012")]
        [InlineData("Profile")]
        [InlineData("home")]
        public void IsValid_AcceptsAllowedNames(string name) {
            Assert.True(UserNamePolicy.IsValid(name));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("1234567890123456")]
        [InlineData("details")]
        [InlineData("DETAILS")]
        [InlineData("Index")]
        [InlineData("eDiT")]
        [InlineData("settings")]
        [InlineData("search")]
        [InlineData("follow")]
        [InlineData("a.b")]
        [InlineData("a-b")]
        [InlineData("a/b")]
        [InlineData("user@host")]
        [InlineData("abc\n")]
        [InlineData(" user")]
        [InlineData("あ")]
        public void IsValid_RejectsInvalidOrReservedNames(string? name) {
            Assert.False(UserNamePolicy.IsValid(name));
        }

        [Theory]
        [InlineData("details", false)]
        [InlineData("DETAILS", false)]
        [InlineData("user_1", true)]
        [InlineData("hello-world", false)]
        public void RouteConstraint_AppliesPolicyInBothDirections(string name, bool expected) {
            var constraint = new ProfileUserNameRouteConstraint();
            var values = new RouteValueDictionary { ["id"] = name };
            Assert.Equal(expected, constraint.Match(null, null, "id", values, RouteDirection.IncomingRequest));
            Assert.Equal(expected, constraint.Match(null, null, "id", values, RouteDirection.UrlGeneration));
        }

        [Fact]
        public void RouteConstraint_RejectsMissingId() {
            Assert.False(new ProfileUserNameRouteConstraint().Match(null, null, "id", new RouteValueDictionary(), RouteDirection.IncomingRequest));
        }

        [Theory]
        [InlineData("Details")]
        [InlineData("name.with.dot")]
        [InlineData("1234567890123456")]
        public void RegistrationModels_RejectInvalidUserNames(string name) {
            RegisterBaseViewModel[] models = [
                new RegisterViewModel { UserName = name, Email = "test@example.com", Password = "password", AgreeToTerms = true },
                new PasskeyRegisterViewModel { UserName = name, Email = "test@example.com", AgreeToTerms = true }
            ];
            foreach (var model in models) {
                var errors = model.Validate(new ValidationContext(model)).ToList();
                Assert.Contains(errors, error => error.MemberNames.Contains(nameof(model.UserName)));
            }
        }

        [Theory]
        [InlineData("a")]
        [InlineData("valid_123")]
        public void RegistrationModels_AcceptValidUserNames(string name) {
            RegisterBaseViewModel[] models = [
                new RegisterViewModel { UserName = name, Email = "test@example.com", Password = "password", AgreeToTerms = true },
                new PasskeyRegisterViewModel { UserName = name, Email = "test@example.com", AgreeToTerms = true }
            ];
            foreach (var model in models) {
                Assert.DoesNotContain(model.Validate(new ValidationContext(model)), error => error.MemberNames.Contains(nameof(model.UserName)));
            }
        }
    }
}
