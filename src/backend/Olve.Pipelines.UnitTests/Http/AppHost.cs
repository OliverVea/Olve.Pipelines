using Amazon.Runtime;
using Amazon.S3;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Olve.Pipelines.Configuration;
using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Pipelines.UnitTests.Manifests;
using Olve.Pipelines.UnitTests.Scheduling;

namespace Olve.Pipelines.UnitTests.Http;

/// <summary>
/// The real API (services, JSON, handlers, routes) on a TestServer, with auth off, no hosted services or storage (saves
/// always succeed),
/// and a pipeline on the self-deploy fixture's active version. State is seeded through <see cref="Get{T}"/>.
/// </summary>
internal sealed class AppHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private AppHost(WebApplication app, Pipeline pipeline, PipelineVersion version)
    {
        _app = app;
        Pipeline = pipeline;
        Version = version;
        Client = app.GetTestClient();
    }

    public HttpClient Client { get; }
    public Pipeline Pipeline { get; }
    public PipelineVersion Version { get; }

    public T Get<T>() where T : notnull => _app.Services.GetRequiredService<T>();

    public static async Task<AppHost> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddPipelineServices();
        builder.Services.AddSingleton<Shared.Persistence.IStateDurability>(new FakeDurability());
        builder.Services.RemoveAll<IHostedService>();
        builder.Services.RemoveAll<IHostedLifecycleService>();
        builder.Services.AddSingleton<IAmazonS3>(new AmazonS3Client(new AnonymousAWSCredentials(), new AmazonS3Config { ServiceURL = "http://127.0.0.1:1" }));
        builder.Services.AddSingleton(new StorageOptions("unused"));
        builder.Configuration["Auth:Disable"] = "true";
        builder.ConfigureJson();
        builder.ConfigureAuthentication();
        builder.Services.AddApiErrors();
        Api.PipelinesApi.AddPipelinesApi(builder.Services);
        builder.Services.AddApiHandlers();
        var app = builder.Build();
        app.MapAuthentication();
        app.MapApi();
        await app.StartAsync();

        var services = app.Services;
        var pipeline = TestRunDomain.Pick(services.GetRequiredService<PipelineService>().Create("widgets"));
        var version = TestRunDomain.Pick(services.GetRequiredService<PipelineVersionService>().Add(
            pipeline.Id, ManifestFixture.Text, "sha256:" + Guid.NewGuid().ToString("N"), "1111111", new Dictionary<string, int>(), new Dictionary<string, int>()));
        TestRunDomain.Pick(services.GetRequiredService<SwitchService>().Switch(pipeline.Id, version.Id));
        return new AppHost(app, pipeline, version);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
    }
}
