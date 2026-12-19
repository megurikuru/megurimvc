using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Meguri.Validation {
    public static class UserNamePolicy {
        private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase) {
            "details", "index", "edit", "settings", "search", "follow"
        };

        public static bool IsValid(string? name) {
            if (string.IsNullOrEmpty(name) || name.Length > 15 || ReservedNames.Contains(name)) return false;
            foreach (var c in name) {
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_')) return false;
            }
            return true;
        }
    }

    public sealed class ProfileUserNameRouteConstraint : IRouteConstraint {
        public bool Match(HttpContext? httpContext, IRouter? route, string routeKey, RouteValueDictionary values, RouteDirection routeDirection) {
            return values.TryGetValue(routeKey, out var value) && UserNamePolicy.IsValid(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
