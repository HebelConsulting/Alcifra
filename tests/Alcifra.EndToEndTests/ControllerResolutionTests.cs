using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Alcifra.EndToEndTests;

// Building a controller is what a request does FIRST. #2624 gave CertificatesController a new constructor dependency
// and registered it nowhere: every unit and integration test stayed green while EVERY /api/certificates request — on
// every E2E and UI leg, all at once — answered 500 (main went red at 43c99e6e). A DI-only defect is invisible to
// tests that never build the controller, so this resolves each one from the host's own container.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public sealed class ControllerResolutionTests
{
    private readonly E2EApiFactory _factory;

    public ControllerResolutionTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public void Every_controller_resolves_from_the_service_provider()
    {
        var controllers = _factory.Services.GetRequiredService<IActionDescriptorCollectionProvider>()
            .ActionDescriptors.Items.OfType<ControllerActionDescriptor>()
            .Select(descriptor => descriptor.ControllerTypeInfo.AsType())
            .Distinct()
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .ToList();

        // Anti-vacuity: a descriptor change must not quietly leave this guard watching nothing.
        Assert.True(controllers.Count > 25,
            $"Only {controllers.Count} controllers found — the action descriptors changed and this guard stopped seeing them.");

        var unresolved = new List<string>();
        foreach (var controller in controllers)
        {
            try
            {
                using var scope = _factory.Services.CreateScope();
                // MVC's own way: the controller type is constructed, its constructor dependencies resolved from DI
                // (DefaultControllerActivator). An unregistered dependency is what answered 500 on every request.
                _ = ActivatorUtilities.CreateInstance(scope.ServiceProvider, controller);
            }
            catch (InvalidOperationException e)
            {
                unresolved.Add($"  {controller.Name} — {e.Message}");
            }
        }

        Assert.True(unresolved.Count == 0,
            "These controllers cannot be constructed from the container, so their every request would answer 500. "
            + "Register what they ask for:\n" + string.Join("\n", unresolved));
    }
}
