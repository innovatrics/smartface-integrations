using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using System.Net.Http;
using Innovatrics.SmartFace.Integrations.Shared.Logging;
using Innovatrics.SmartFace.Integrations.Shared.Extensions;
using Innovatrics.SmartFace.Integrations.AeosDashboards.AnalyticsReporting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.IIS;
using System.Linq;
using Microsoft.Extensions.Logging;
using Innovatrics.SmartFace.Integrations.AeosDashboards.Infopoint;

namespace Innovatrics.SmartFace.Integrations.AeosDashboards
{
    public class Program
    {
        public const string LOG_FILE_NAME = "SmartFace.Integrations.AeosDashboards.log";
        public const string JSON_CONFIG_FILE_NAME = "appsettings.json";
        /// <summary>Optional, gitignored, never published: local overrides (e.g. real AEpu host names for run-local.sh).</summary>
        public const string LOCAL_JSON_CONFIG_FILE_NAME = "appsettings.local.json";

        private static readonly HttpClient httpClientSoap = new HttpClient();

        private static void Main(string[] args)
        {
            try
            {
                var configurationRoot = ConfigureBuilder(args);

                var logger = ConfigureLogger(args, configurationRoot);

                Log.Information("Nedap Dashboards Adapter Starting up.");

                var hostBuilder = CreateHostBuilder(args, logger, configurationRoot);
                using var host = hostBuilder.Build();

                host.Run();
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Host failed.");
                Log.CloseAndFlush();
                throw;
            }

            Log.Information("Program exited successfully.");
            Log.CloseAndFlush();
        }

        private static Serilog.ILogger ConfigureLogger(string[] args, IConfiguration configuration)
        {
            var commonAppDataDirPath = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolderOption.Create);

            // ReSharper disable once StringLiteralTypo
            var logDir = Path.Combine(Path.Combine(commonAppDataDirPath, "Innovatrics", "SmartFace2AeosDashboards"));
            logDir = configuration.GetValue<string>("Serilog:LogDirectory", logDir);            
            var logFilePath = System.IO.Path.Combine(logDir, LOG_FILE_NAME);

            var logger = LoggingSetup.SetupBasicLogging(logFilePath, configuration);

            return logger;
        }

        private static IServiceCollection ConfigureServices(IServiceCollection services, Serilog.ILogger logger, IConfiguration configuration)
        {
            services.AddHttpClient();
            services.AddHttpClient(AnalyticsReportingHostedService.HttpClientName);
            services.AddSmartFaceGraphQLClient()
                            .ConfigureHttpClient((serviceProvider, httpClient) =>
                            {});
            services.AddSingleton<Serilog.ILogger>(logger);
            services.AddSingleton<IAeosDataAdapter, AeosDataAdapter>();
            services.AddSingleton<IDataOrchestrator, DataOrchestrator>();
            services.AddHostedService<MainHostedService>();
            services.AddHostedService<AnalyticsReportingHostedService>();

            // Infopoint customer screens (AeosDashboards:LockerExperiences). Read-only towards AEOS.
            services.Configure<LockerExperiencesOptions>(configuration.GetSection(LockerExperiencesOptions.SectionName));
            services.AddSingleton<InfopointRegistry>();
            services.AddSingleton<LockerAssignmentTracker>();
            services.AddSingleton<IScreenTypeHandler, BikeLocksScreen>();
            services.AddSingleton<IScreenTypeHandler, CourierDeliveryMailScreen>();
            services.AddSingleton<IScreenTypeHandler, CourierDeliveryFoodScreen>();
            services.AddSingleton<IScreenTypeHandler, CloakRoomScreen>();
            services.AddSingleton<IScreenTypeHandler, PersonalLockerScreen>();
            services.AddSingleton<DryRunState>();
            services.AddSingleton<LockerPermissionService>();
            services.AddSingleton<InfopointScreenService>();
            services.AddSingleton<InfopointActionService>();
            services.AddSingleton<AeosEventWatcher>();
            services.AddHostedService(sp => sp.GetRequiredService<AeosEventWatcher>());
            
            // Add MVC services with proper configuration
            services.AddControllersWithViews()
                .AddRazorOptions(options =>
                {
                    options.ViewLocationFormats.Clear();
                    options.ViewLocationFormats.Add("/Views/{1}/{0}.cshtml");
                    options.ViewLocationFormats.Add("/Views/Shared/{0}.cshtml");
                })
                .AddApplicationPart(typeof(Program).Assembly);

            services.AddSwaggerGen(c =>
            {
                var xmlFile = $"{System.Reflection.Assembly.GetExecutingAssembly().GetName().Name}.xml";
                var xmlPath = System.IO.Path.Combine(AppContext.BaseDirectory, xmlFile);
                c.IncludeXmlComments(xmlPath);
            });

            return services;
        }

        private static IConfigurationRoot ConfigureBuilder(string[] args)
        {
            return new ConfigurationBuilder()
                    .SetMainModuleBasePath()
                    .AddJsonFile(JSON_CONFIG_FILE_NAME, optional: false)
                    .AddJsonFile(LOCAL_JSON_CONFIG_FILE_NAME, optional: true)
                    .AddEnvironmentVariables()
                    .AddEnvironmentVariables($"SF_INT_AeosDashboards_")
                    .AddCommandLine(args)
                    .Build();
        }

        public static IHostBuilder CreateHostBuilder(string[] args, Serilog.ILogger logger, IConfigurationRoot configurationRoot)
        {
            return Host.CreateDefaultBuilder(args)
                .ConfigureAppConfiguration(builder =>
                {
                    builder.Sources.Clear();
                    builder.AddConfiguration(configurationRoot);
                })
                .ConfigureServices((context, services) =>
                {
                    ConfigureServices(services, logger, configurationRoot);
                })
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.UseStartup<Startup>();
                    webBuilder.UseWebRoot("wwwroot");
                    webBuilder.UseUrls("http://*:80");
                })
                .UseSerilog()
                .UseSystemd()
                .UseWindowsService();
        }
    }

    public class Startup
    {
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }

            app.UseStaticFiles();
            app.UseRouting();

            app.UseSwagger();
            app.UseSwaggerUI(c =>
            {
                c.SwaggerEndpoint("/swagger/v1/swagger.json", "Locker Analytics API V1");
                c.RoutePrefix = "swagger";
            });

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllerRoute(
                    name: "lockerManagement",
                    pattern: "lockerManagement",
                    defaults: new { controller = "LockerManagement", action = "Index" });
                
                endpoints.MapControllerRoute(
                    name: "default",
                    pattern: "{controller=LockerAnalytics}/{action=Index}/{id?}");
                
                // Add a fallback route for the root URL
                endpoints.MapGet("/", context =>
                {
                    context.Response.Redirect("/LockerAnalytics");
                    return Task.CompletedTask;
                });
            });
        }

        public void ConfigureServices(IServiceCollection services)
        {
            /*
            services.Configure<KestrelServerOptions>(options =>
            {
                options.ListenLocalhost(80);
            });
            */
            services.AddSwaggerGen(c =>
            {
                var xmlFile = $"{System.Reflection.Assembly.GetExecutingAssembly().GetName().Name}.xml";
                var xmlPath = System.IO.Path.Combine(AppContext.BaseDirectory, xmlFile);
                c.IncludeXmlComments(xmlPath);
            });
        }
    }
}
