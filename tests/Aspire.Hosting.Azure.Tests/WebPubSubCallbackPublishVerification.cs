// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Utils;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.Azure.Tests;

public sealed class WebPubSubCallbackPublishVerification(ITestOutputHelper output)
{
    [Theory]
    [InlineData(false, "callback-containerapp")]
    [InlineData(true, "callback-website")]
    public async Task GeneratedDeploymentAppHostPublishesCallbackAndIdentity(bool appService, string targetName)
    {
        using var workspace = TemporaryWorkspace.Create(output);
        var callbackProject = Path.Combine(workspace.Path, "Callback.csproj");
        File.WriteAllText(callbackProject, """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        using var builder = TestDistributedApplicationBuilder.Create(DistributedApplicationOperation.Publish);
        if (appService)
        {
            builder.AddAzureAppServiceEnvironment("infra");
        }
        else
        {
            builder.AddAzureContainerAppEnvironment("infra");
        }

        var pubsub = builder.AddAzureWebPubSub("pubsub").WithParameter("sku", "Standard_S1");
        var hub = pubsub.AddHub("chat");
        var callback = builder.AddDotnetProject("callback", callbackProject)
            .WithHttpEndpoint(targetPort: 8080)
            .WithExternalHttpEndpoints()
            .WithReference(hub)
            .WithEnvironment("PUBSUB_ENDPOINT", pubsub.Resource.ConnectionStringExpression);
        if (!appService)
        {
            callback.PublishAsAzureContainerApp((_, app) => app.Template.Scale.MaxReplicas = 1);
        }

        hub.AddEventHandler($"{callback.GetEndpoint("http")}/callbacks/{{hub}}/{{event}}?source=deployment",
            systemEvents: ["connected"]);

        using var application = builder.Build();
        await AzureManifestUtils.ExecuteBeforeStartHooksAsync(application, TestContext.Current.CancellationToken);
        var target = Assert.IsAssignableFrom<AzureProvisioningResource>(callback.Resource.GetDeploymentTargetAnnotation()!.DeploymentTarget);
        Assert.Equal(targetName, target.Name);

        var model = application.Services.GetRequiredService<DistributedApplicationModel>();
        var roles = Assert.Single(model.Resources.OfType<AzureProvisioningResource>(), r => r.Name == "callback-roles-pubsub");
        var (_, roleBicep) = await AzureManifestUtils.GetManifestWithBicep(roles, skipPreparer: true);
        Assert.Contains("12cf5a90-567b-43ae-8102-96cf46c7d9b4", roleBicep, StringComparison.Ordinal);

        var (hubManifest, hubBicep) = await AzureManifestUtils.GetManifestWithBicep(hub.Resource, skipPreparer: true);
        Assert.Equal($"{{{targetName}.outputs.http_url}}/callbacks/{{hub}}/{{event}}?source=deployment", hubManifest["params"]!["chat_url_0"]!.ToString());
        Assert.Contains("'connected'", hubBicep, StringComparison.Ordinal);

        var (_, targetBicep) = await AzureManifestUtils.GetManifestWithBicep(target, skipPreparer: true);
        Assert.Contains("'AZURE_CLIENT_ID'", targetBicep, StringComparison.Ordinal);
        Assert.Contains("'PUBSUB_ENDPOINT'", targetBicep, StringComparison.Ordinal);
        if (!appService)
        {
            Assert.Contains("maxReplicas: 1", targetBicep, StringComparison.Ordinal);
        }
    }
}
