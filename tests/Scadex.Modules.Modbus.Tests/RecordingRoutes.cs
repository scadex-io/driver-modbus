using Scadex.Sdk.AspNetCore.Modules;

namespace Scadex.Modules.Modbus.Tests;

/// <summary>
/// An <see cref="IModuleEndpointRouteBuilder"/> that only remembers what was mapped, so a module's routes can be listed without a gateway.
/// (The gateway's own collector also checks the patterns and applies the policy; its tests live in the gateway's repository.)
/// </summary>
internal sealed class RecordingRoutes : IModuleEndpointRouteBuilder
{
    public sealed record Route(string Method, string Pattern);

    private readonly List<Route> _routes = [];

    public IReadOnlyList<Route> Routes => _routes;

    public bool Has(string method, string pattern) => _routes.Contains(new Route(method, pattern));

    public IModuleEndpointConventionBuilder MapGet(string pattern, Delegate handler) => Add("GET", pattern);
    public IModuleEndpointConventionBuilder MapPost(string pattern, Delegate handler) => Add("POST", pattern);
    public IModuleEndpointConventionBuilder MapPut(string pattern, Delegate handler) => Add("PUT", pattern);
    public IModuleEndpointConventionBuilder MapPatch(string pattern, Delegate handler) => Add("PATCH", pattern);
    public IModuleEndpointConventionBuilder MapDelete(string pattern, Delegate handler) => Add("DELETE", pattern);

    private Convention Add(string method, string pattern)
    {
        _routes.Add(new Route(method, pattern));
        return new Convention();
    }

    private sealed class Convention : IModuleEndpointConventionBuilder
    {
        public IModuleEndpointConventionBuilder WithName(string name) => this;
        public IModuleEndpointConventionBuilder WithSummary(string summary) => this;
        public IModuleEndpointConventionBuilder WithDescription(string description) => this;
        public IModuleEndpointConventionBuilder Produces(int statusCode, string? contentType = null) => this;
        public IModuleEndpointConventionBuilder WritesTagValues() => this;
        public IModuleEndpointConventionBuilder Public(PublicRoute limits) => this;
    }
}
