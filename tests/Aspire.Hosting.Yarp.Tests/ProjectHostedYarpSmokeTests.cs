// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using Aspire.Hosting.Testing;
using Aspire.Hosting.Utils;
using Aspire.Hosting.Yarp.Transforms;

namespace Aspire.Hosting.Yarp.Tests;

public class ProjectHostedYarpSmokeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RequestsReachEachConfiguredNode()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = timeout.Token;
        var path = Environment.GetEnvironmentVariable("YARP_SMOKE_NODE_PROJECT")
            ?? throw new InvalidOperationException("The smoke node project was not provided.");
        using var builder = TestDistributedApplicationBuilder.Create(options =>
        {
            options.DisableDashboard = true;
            options.TrustDeveloperCertificate = false;
        }, output);

        var first = builder.AddDotnetProject("first", path, options => options.ExcludeLaunchProfile = true)
            .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
            .WithEnvironment("NODE", "first")
            .WithHttpHealthCheck("/health");
        var second = builder.AddDotnetProject("second", path, options => options.ExcludeLaunchProfile = true)
            .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
            .WithEnvironment("NODE", "second")
            .WithHttpHealthCheck("/health");
        var gateway = builder.AddDotnetProject("project-gateway", path, options => options.ExcludeLaunchProfile = true)
            .WithHttpEndpoint(env: "ASPNETCORE_HTTP_PORTS")
            .WithEnvironment("NODE", "project-gateway")
            .WithYarp(yarp => yarp.AddRoute("/first/{**catchall}", first).WithTransformPathRemovePrefix("/first"))
            .WithYarp(yarp => yarp.AddRoute("/second/{**catchall}", second.GetEndpoint("http")).WithTransformPathRemovePrefix("/second"))
            .WaitFor(first)
            .WaitFor(second)
            .WithHttpHealthCheck("/health");
        var container = builder.AddYarp("container-gateway")
            .WithConfiguration(yarp => yarp.AddRoute("/legacy/{**catchall}", first.GetEndpoint("http"))
                .WithTransformPathRemovePrefix("/legacy"))
            .WaitFor(first)
            .WithHttpHealthCheck("/missing", 404);

        await using var app = builder.Build();
        await app.StartAsync(ct);
        await app.ResourceNotifications.WaitForResourceHealthyAsync(first.Resource.Name, ct);
        await app.ResourceNotifications.WaitForResourceHealthyAsync(second.Resource.Name, ct);
        await app.ResourceNotifications.WaitForResourceHealthyAsync(gateway.Resource.Name, ct);
        await app.ResourceNotifications.WaitForResourceHealthyAsync(container.Resource.Name, ct);

        using var firstClient = app.CreateHttpClient(first.Resource.Name, "http");
        using var secondClient = app.CreateHttpClient(second.Resource.Name, "http");
        using var gatewayClient = app.CreateHttpClient(gateway.Resource.Name, "http");
        using var containerClient = app.CreateHttpClient(container.Resource.Name, "http");

        Assert.Equal("first:direct", await firstClient.GetStringAsync("/payload/direct", ct));
        Assert.Equal("second:direct", await secondClient.GetStringAsync("/payload/direct", ct));
        Assert.Equal("project-gateway", await gatewayClient.GetStringAsync("/local", ct));
        Assert.Equal("first:proxied", await gatewayClient.GetStringAsync("/first/payload/proxied", ct));
        Assert.Equal("second:proxied", await gatewayClient.GetStringAsync("/second/payload/proxied", ct));
        Assert.Equal("first:proxied", await containerClient.GetStringAsync("/legacy/payload/proxied", ct));

        using var projectMissing = await gatewayClient.GetAsync("/missing", ct);
        using var containerMissing = await containerClient.GetAsync("/missing", ct);
        Assert.Equal(HttpStatusCode.NotFound, projectMissing.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, containerMissing.StatusCode);

        await app.StopAsync(ct);
    }
}
