var builder = WebApplication.CreateBuilder(args);
if (builder.Configuration["NODE"] == "project-gateway")
{
    builder.Services.AddServiceDiscovery();
    builder.Services.AddReverseProxy()
        .LoadFromConfig(builder.Configuration.GetRequiredSection("ReverseProxy"))
        .AddServiceDiscoveryDestinationResolver();
}

var app = builder.Build();
var node = app.Configuration["NODE"];
app.MapGet("/health", () => "healthy");
if (node == "project-gateway")
{
    app.MapGet("/local", () => "project-gateway");
    app.MapReverseProxy();
}
else
{
    app.MapGet("/payload/{id}", (string id) => $"{node}:{id}");
}

app.Run();
