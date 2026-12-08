extern alias PollyLegacy;

using Dan.Common.Extensions;
using Dan.Common.Interfaces;
using Dan.Common.Services;
using Dan.Plugin.Tilda;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using System;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading.Tasks;
using Altinn.ApiClients.Maskinporten.Interfaces;
using Altinn.ApiClients.Maskinporten.Services;
using Azure.Identity;
using Dan.Plugin.Tilda.Clients;
using Dan.Plugin.Tilda.Interfaces;
using Dan.Plugin.Tilda.Mappers;
using Dan.Plugin.Tilda.Services;
using Dan.Plugin.Tilda.TildaSources;
using Dan.Plugin.Tilda.Utils;
using Microsoft.Azure.Cosmos.Fluent;
using Polly.Retry;
using StackExchange.Redis;
using Dan.Plugin.Tilda.Config;
using Microsoft.Extensions.Options;
using Settings = Dan.Plugin.Tilda.Config.Settings;

var host = new HostBuilder()
    .ConfigureDanPluginDefaults()
    .ConfigureAppConfiguration((_, configuration) =>
    {
        configuration
            .AddJsonFile("worker-logging.json", optional:true);
    })
    .ConfigureLogging((context, logging) => logging.Apply(context.Configuration))
    .ConfigureServices((context, services) =>
    {
        // This makes IOption<Settings> available in the DI container.
        var configurationRoot = context.Configuration;
        services.Configure<Settings>(configurationRoot);

        // Bind a local copy for use during service registration, without building an
        // intermediate service provider (which would construct duplicate singletons)
        var settings = configurationRoot.Get<Settings>();

        DefaultAzureCredential credentials = new();
        services.AddSingleton(credentials);

        // Certificates and the P6/P9 lists are loaded lazily from Key Vault through a
        // thread-safe async cache on Settings (see Settings/CachedSecret), sharing this
        // credential instead of probing a fresh DefaultAzureCredential per read.
        services.PostConfigure<Settings>(s => s.SecretStore = new KeyVault(s.KvName, credentials));

        // Dan.Common applies SafeHttpClientTimeout (default 30s) as HttpClient.Timeout on
        // SafeHttpClient. The per-attempt timeout inside the resilience pipeline must be strictly
        // shorter, otherwise the outer cancellation fires first and the breaker never sees the
        // failure (which is exactly the production behaviour this guards against).
        var safeHttpClientTimeoutSeconds = int.TryParse(configurationRoot["SafeHttpClientTimeout"], out var configuredTimeout)
            ? configuredTimeout
            : 30;
        if (settings.SafeHttpClientAttemptTimeoutSeconds <= 0 ||
            settings.SafeHttpClientAttemptTimeoutSeconds >= safeHttpClientTimeoutSeconds)
        {
            throw new InvalidOperationException(
                $"SafeHttpClientAttemptTimeoutSeconds ({settings.SafeHttpClientAttemptTimeoutSeconds}) must be > 0 and < SafeHttpClientTimeout ({safeHttpClientTimeoutSeconds})");
        }
        // In case of still using access key (or local redis),
        if (settings.RedisConnectionString.Contains("password=") ||
            settings.RedisConnectionString.Contains("127.0.0.1"))
        {
            services.AddStackExchangeRedisCache(option =>
            {
                option.Configuration = settings.RedisConnectionString;
            });
            services.AddSingleton<IConnectionMultiplexer>(ConnectionMultiplexer.Connect(settings.RedisConnectionString));
        }
        else
        {
            var configurationOptions = ConfigurationOptions
                .Parse(settings.RedisConnectionString)
                .ConfigureForAzureWithTokenCredentialAsync(credentials)
                .GetAwaiter().GetResult();

            IConnectionMultiplexer connectionMultiplexer = ConnectionMultiplexer.Connect(configurationOptions);
            services.AddSingleton(connectionMultiplexer);
            services.AddStackExchangeRedisCache(option =>
            {
                option.ConnectionMultiplexerFactory = () => Task.FromResult(connectionMultiplexer);
            });
        }

        if (Settings.CosmosDbConnection.StartsWith("AccountEndpoint="))
        {
            services.AddSingleton(_ => new CosmosClientBuilder(Settings.CosmosDbConnection).Build());
        }
        else
        {
            services.AddSingleton(_ => new CosmosClientBuilder(Settings.CosmosDbConnection, credentials).Build());

        }
        services.AddSingleton<IEntityRegistryService, EntityRegistryService>();
        services.AddSingleton<IEvidenceSourceMetadata, Metadata>();
        services.AddSingleton<ITokenCacheProvider, MemoryTokenCacheProvider>();
        services.AddSingleton<IMaskinportenService, MaskinportenService>();

        services.AddTransient<IMtamCounterClient, MtamCounterClient>();
        services.AddTransient<IAlertMessageSender, AlertMessageSender>();
        services.AddTransient<IAlertMessageMapper, AlertMessageMapper>();
        services.AddTransient<IEvidenceService, EvidenceService>();
        services.AddTransient<IBrregService, BrregService>();
        services.AddTransient<IFilterService, FilterService>();
        services.AddTransient<IUriFormatter, UriFormatter>();

        // Registers all implementations of ITildaDataSources under that interface, making it accessible with
        // dependency injection by injecting IEnumerable<ITildaDataSource> in constructor
        var types = Assembly.GetAssembly(typeof(Program))!
            .ExportedTypes
            .Where(type =>
                type is { IsClass: true, Namespace: "Dan.Plugin.Tilda.TildaSources", IsNestedPrivate: false } &&
                typeof(ITildaDataSource).IsAssignableFrom(type) &&
                type != typeof(TildaDataSource) &&
                !string.IsNullOrWhiteSpace(settings.GetClassBaseUri(type.Name)))
            .ToList();
        types.ForEach(type => services.AddTransient(typeof(ITildaDataSource), type));

        services.AddSingleton<ITildaSourceProvider, TildaSourceProvider>();

        // Per-host cap shared by every pool below. The per-request fan-out is bounded, but nothing
        // bounded the pools across concurrent requests, so connections grew without limit until the
        // worker hit WSAENOBUFS (process-global socket-buffer exhaustion, seen on both data.brreg.no
        // and maskinporten.no). Capping per host gives backpressure instead.
        const int maxConnectionsPerHost = 50;

        // Appends to Dan.Common's SafeHttpClient registration (its registry-based circuit
        // breaker policy is replaced with a no-op after host build below):
        //
        // - Pooled connection lifetime: TildaDataSource instances are captured by the singleton
        //   TildaSourceProvider, so their HttpClients (and handler chains) live for the process
        //   lifetime and the factory's handler rotation never applies. Recycling pooled
        //   connections ensures upstream DNS changes (failover, traffic manager) are picked up.
        //
        // - Per-host circuit breaker with an inner per-attempt timeout: each upstream authority
        //   (scheme://host:port) gets its own breaker state, so a failing tilsynsmyndighet fails
        //   fast without affecting calls to the other sources. See SafeHttpClientResilience for
        //   why the timeout has to live inside the pipeline.
        services.AddHttpClient("SafeHttpClient")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = maxConnectionsPerHost,
            })
            .AddPerHostResilience(TimeSpan.FromSeconds(settings.SafeHttpClientAttemptTimeoutSeconds));

        // Also held for the process lifetime by the singleton-captured TildaDataSources
        services.AddHttpClient("AlertHttpClient")
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = maxConnectionsPerHost,
            });

        // Default (unnamed) client: the singleton MaskinportenService's plain HttpClient resolves
        // to this, so it's the pool for maskinporten.no token requests. Bound and recycle it like
        // the rest (otherwise unbounded, and its singleton-captured handler never refreshes DNS).
        services.AddHttpClient(string.Empty)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = maxConnectionsPerHost,
            });

        // Client configured without circuit breaker policies. shorter timeout
        // brreg's enhetsregisteret normally responds in ~200ms; 10s only trips on a genuine
        // stall, and a stall here is non-fatal (org info is added-value enrichment, see
        // AuditFunctionsBase.GetOrganizationsFromBr).
        services.AddHttpClient("ERHttpClient", client =>
        {
            client.Timeout = new TimeSpan(0, 0, 10);
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = maxConnectionsPerHost,
        });

        services.AddHttpClient("KofuviClient", client =>
            {
                client.Timeout = new TimeSpan(0, 0, 5);
            })
        .ConfigurePrimaryHttpMessageHandler(sp =>
        {
            // Runs on each handler rotation (BrregService is transient, so the factory's 2-min
            // rotation applies). The certificate is a cache hit after the first load; blocking
            // here is acceptable because handler creation is synchronous by contract and the
            // isolated worker has no synchronization context.
            var certificate = sp.GetRequiredService<IOptions<Settings>>().Value
                .GetKofuviCertificateAsync().GetAwaiter().GetResult();
            var handler = new HttpClientHandler { MaxConnectionsPerServer = maxConnectionsPerHost };
            handler.ClientCertificates.Add(certificate);
            return handler;
        });

        services.AddResiliencePipeline("alert-pipeline", builder =>
        {
            builder
                .AddRetry(new RetryStrategyOptions
                {
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,  // Adds a random factor to the delay
                    MaxRetryAttempts = 6,
                    Delay = TimeSpan.FromSeconds(5),
                })
                .AddTimeout(TimeSpan.FromSeconds(120));
        });
    })
    .Build();

// Dan.Common wires SafeHttpClient/PluginHttpClient with a single circuit breaker whose state is
// shared across all upstream hosts, meaning a few failures from one tilsynsmyndighet would open
// the circuit for every other source. Replace it with a no-op; the per-host circuit breaker
// registered above provides fail-fast per upstream instead. Calls are bounded primarily by the
// per-attempt timeout inside that pipeline (SafeHttpClientAttemptTimeoutSeconds), with the
// SafeHttpClientTimeout app setting (HttpClient.Timeout) as the outer backstop for stalled bodies.
host.Services.GetRequiredService<PollyLegacy::Polly.Registry.IPolicyRegistry<string>>()["SafeHttpClientPolicy"] =
    PollyLegacy::Polly.Policy.NoOpAsync<HttpResponseMessage>();

await host.RunAsync();
