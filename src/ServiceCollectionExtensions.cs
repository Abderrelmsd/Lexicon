using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Lexicon;

public static class ServiceCollectionExtensions
{
    /// <summary>Registers the model (built from every <see cref="AddLexiconModel"/>), the compiler and the catalog.</summary>
    public static IServiceCollection AddLexicon(this IServiceCollection services, Action<ModelOptions>? configure = null)
    {
        var options = new ModelOptions();
        configure?.Invoke(options);
        services.TryAddSingleton(provider => new SemanticModel(provider.GetServices<ModelContribution>(), options));
        services.TryAddSingleton<InMemoryTenantModelSource>();
        services.TryAddSingleton<ITenantModelSource>(provider => provider.GetRequiredService<InMemoryTenantModelSource>());
        services.TryAddSingleton<ISemanticCompiler, SemanticCompiler>();
        services.TryAddSingleton<ISemanticCatalog, SemanticCatalog>();
        return services;
    }

    /// <summary>Adds a module's part of the model.</summary>
    public static IServiceCollection AddLexiconModel(this IServiceCollection services, string module, Action<ModelBuilder> build) =>
        services.AddSingleton(new ModelContribution(module, build));
}
