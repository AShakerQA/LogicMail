using LogicMail.Extensions;
using Microsoft.Azure.WebJobs;
using Microsoft.Azure.WebJobs.Description;
using Microsoft.Azure.WebJobs.Host.Config;
using Microsoft.Azure.WebJobs.Hosting;
using Microsoft.Azure.Workflows.ServiceProviders.Abstractions;
using Microsoft.Extensions.DependencyInjection.Extensions;

[assembly: WebJobsStartup(typeof(LogicMailStartup))]

namespace LogicMail.Extensions;

public sealed class LogicMailStartup : IWebJobsStartup
{
    public void Configure(IWebJobsBuilder builder)
    {
        builder.Services.TryAddSingleton<LogicMailServiceOperationsProvider>();
        builder.AddExtension<LogicMailExtension>();
    }
}

[Extension("LogicMailServiceProvider", configurationSection: "LogicMailServiceProvider")]
public sealed class LogicMailExtension : IExtensionConfigProvider
{
    public LogicMailExtension(ServiceOperationsProvider registry, LogicMailServiceOperationsProvider provider)
    {
        registry.RegisterService(
            serviceName: LogicMailServiceOperationsProvider.ServiceName,
            serviceOperationsProviderId: LogicMailServiceOperationsProvider.ServiceId,
            serviceOperationsProviderInstance: provider);
    }

    // An action-only provider has no trigger bindings to initialise.
    public void Initialize(ExtensionConfigContext context) { }
}
