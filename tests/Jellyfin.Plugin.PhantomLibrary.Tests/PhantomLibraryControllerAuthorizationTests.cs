using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.PhantomLibrary.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Routing;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

/// <summary>
/// The item-page source picker and kebab actions run as the signed-in (usually non-admin) user.
/// A controller-wide RequiresElevation policy made every picker call 403 for household users, so
/// the picker never rendered for them. Pin which endpoints are user-facing and which are admin-only.
/// </summary>
public class PhantomLibraryControllerAuthorizationTests
{
    private static readonly string[] UserFacing =
    {
        "Materialise/{itemId}",
        "Queue/{itemId}",
        "Items/ResolveExternalId/{itemId}",
        "Items/{externalId}/Sources",
        "Items/{externalId}/Sources/Reset",
        "Items/{externalId}/Sources/RejectCurrent",
        "Items/{externalId}/Sources/MaterialiseCandidate",
    };

    private static readonly string[] AdminOnly =
    {
        "Recommendations/Ingest",
        "Status",
        "UserPrefs",
        "UserPrefs/{userId}",
    };

    private static bool RequiresElevation(MethodInfo m)
        => m.GetCustomAttributes<AuthorizeAttribute>().Any(a => a.Policy == "RequiresElevation")
           || typeof(PhantomLibraryController).GetCustomAttributes<AuthorizeAttribute>().Any(a => a.Policy == "RequiresElevation");

    private static MethodInfo[] Endpoints(string template)
        => typeof(PhantomLibraryController).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any(h => h.Template == template))
            .ToArray();

    [Fact]
    public void ControllerRequiresAnAuthenticatedUser()
        => Assert.Contains(typeof(PhantomLibraryController).GetCustomAttributes<AuthorizeAttribute>(), a => a.Policy is null);

    [Fact]
    public void PickerEndpointsAreOpenToSignedInUsers()
    {
        foreach (var template in UserFacing)
        {
            var methods = Endpoints(template);
            Assert.NotEmpty(methods);
            Assert.All(methods, m => Assert.False(RequiresElevation(m), template + " must not require admin"));
        }
    }

    [Fact]
    public void AdminEndpointsStayAdminOnly()
    {
        foreach (var template in AdminOnly)
        {
            var methods = Endpoints(template);
            Assert.NotEmpty(methods);
            Assert.All(methods, m => Assert.True(RequiresElevation(m), template + " must require admin"));
        }
    }
}
