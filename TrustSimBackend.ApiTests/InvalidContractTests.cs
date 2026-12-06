using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace TrustSimBackend.ApiTests;

/// <summary>Binding/transport contract cases stay separate from authored business/state cases in reports.</summary>
public class InvalidContractTests(ApiHost host) : IClassFixture<ApiHost>
{
    [Fact]
    public async Task EveryInputEndpoint_RejectsReviewedInvalidContract_WithExactStatus()
    {
        using var buyer = await host.Login("buyer"); using var admin = await host.Login("admin");
        var errors = new List<string>();
        foreach (var endpoint in host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var action = endpoint.Metadata.GetMetadata<ControllerActionDescriptor>(); if (action == null) continue;
            var template = endpoint.RoutePattern.RawText!;
            var auth = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var roles = auth.SelectMany(a => (a.Roles ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToArray();
            var client = roles.Length > 0 && !roles.Contains("USER", StringComparer.OrdinalIgnoreCase) ? admin : buyer;
            foreach (var method in endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
            {
                var path = "/" + template.TrimStart('/');
                var id = method + " /" + template;
                var hasGuid = endpoint.RoutePattern.Parameters.Any(p => p.ParameterPolicies.Any(c => c.Content == "guid"));
                foreach (var parameter in endpoint.RoutePattern.Parameters)
                    path = Regex.Replace(path, "\\{" + Regex.Escape(parameter.Name) + @"[^}]*\}", parameter.Name == "operation" ? "claim" : hasGuid ? "not-a-guid" : "MISSING-RESOURCE");
                var operations = endpoint.RoutePattern.Parameters.Any(p => p.Name == "operation") ? new[] { "claim", "reassign", "unassign", "priority", "notes" } : new[] { "" };
                foreach (var operation in operations)
                {
                    var actualPath = operation.Length > 0 ? path[..path.LastIndexOf("claim", StringComparison.Ordinal)] + operation : path;
                    var eid = operation.Length > 0 ? method + " " + Regex.Replace("/" + template, @"\{operation[^}]*\}", operation) : id;
                    HttpContent? content = null; var expected = 400; var applicable = true;
                    var body = action.Parameters.Any(p => p.BindingInfo?.BindingSource?.Id == "Body");
                    var multipart = endpoint.Metadata.GetMetadata<ConsumesAttribute>()?.ContentTypes.Contains("multipart/form-data") == true;
                    if (hasGuid) { expected = 404; content = multipart ? new MultipartFormDataContent() : new StringContent("{}", Encoding.UTF8, "application/json"); }
                    else if (body) content = new StringContent("{", Encoding.UTF8, "application/json");
                    else if (multipart) content = new MultipartFormDataContent();
                    else
                    {
                        string? query = null;
                        foreach (var parameter in action.Parameters.Where(p => p.ParameterType != typeof(CancellationToken)))
                        {
                            var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
                            if (type == typeof(int) || type == typeof(long) || type == typeof(decimal) || type == typeof(bool) || type == typeof(Guid) || type == typeof(DateTime) || type == typeof(float) || type.IsEnum) { query = parameter.Name; break; }
                            if (type.GetProperty("PageIndex")?.PropertyType == typeof(int)) { query = "pageIndex"; break; }
                        }
                        if (query == null) applicable = false;
                        else actualPath += "?" + query + "=not-a-valid-value";
                    }
                    if (!applicable) continue; // Listed explicitly as no input in the coverage obligations, never as a business pass.
                    using var request = new HttpRequestMessage(new HttpMethod(method), actualPath) { Content = method == "GET" ? null : content };
                    try { await BusinessCase.Check(await client.SendAsync(request), eid, "invalidContract", expected); }
                    catch (Xunit.Sdk.XunitException ex) { errors.Add(eid + ": " + ex.Message); }
                }
            }
        }
        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }
}
