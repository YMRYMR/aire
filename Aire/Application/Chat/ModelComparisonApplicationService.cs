using System.Diagnostics;
using Aire.Data;
using Aire.Providers;

namespace Aire.AppLayer.Chat;

/// <summary>Executes a one-turn, text-only comparison without using the active chat session.</summary>
public sealed class ModelComparisonApplicationService
{
    public sealed record ComparisonResult(int ProviderId, string ProviderName, string Model,
        bool IsSuccess, string Content, int TokensUsed, long DurationMilliseconds, string? ErrorMessage);

    private readonly Func<Provider, OpenAiProvider> _createProvider;

    public ModelComparisonApplicationService() : this(provider => (OpenAiProvider)ProviderCatalog.CreateRuntimeProvider(provider.Type)) { }

    internal ModelComparisonApplicationService(Func<Provider, OpenAiProvider> createProvider)
        => _createProvider = createProvider;

    public async Task<ComparisonResult[]> CompareAsync(IEnumerable<Provider> configuredProviders,
        IReadOnlyList<int> providerIds, string prompt, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("A comparison prompt is required.");
        if (providerIds.Count is < 2 or > 3 || providerIds.Distinct().Count() != providerIds.Count)
            throw new ArgumentException("Select two or three distinct provider IDs.");

        cancellationToken.ThrowIfCancellationRequested();
        var configured = configuredProviders.ToDictionary(p => p.Id);
        var selected = new List<Provider>();
        foreach (var id in providerIds)
        {
            if (!configured.TryGetValue(id, out var provider) || !provider.IsEnabled)
                throw new ArgumentException("Each comparison provider must exist and be enabled.");
            // Avoid session-based, CLI and image-generation providers in this first text-only
            // comparison; their capabilities/permissions differ from ordinary HTTP chat.
            if (!ProviderCatalog.TryGetDescriptor(provider.Type, out var descriptor) ||
                descriptor.Type is not ("OpenAI" or "Groq" or "OpenRouter" or "Mistral" or "DeepSeek" or "Inception" or "Zai") ||
                string.IsNullOrWhiteSpace(provider.Model) || string.IsNullOrWhiteSpace(provider.ApiKey))
                throw new ArgumentException("Comparison currently requires configured OpenAI-compatible text providers.");
            selected.Add(provider);
        }

        return await Task.WhenAll(selected.Select(provider => CompareOneAsync(provider,
            prompt, cancellationToken))).ConfigureAwait(false);
    }

    private async Task<ComparisonResult> CompareOneAsync(Provider provider,
        string prompt, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var stopwatch = Stopwatch.StartNew();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var runtime = _createProvider(provider);
            var config = ProviderRegistry.BuildProviderConfig(provider);
            config.MaxTokens = config.MaxTokens > 0 ? Math.Min(config.MaxTokens, 1024) : 1024;
            config.TimeoutMinutes = config.TimeoutMinutes > 0 ? Math.Min(config.TimeoutMinutes, 2) : 2;
            config.EnabledToolCategories = [];
            config.SkipNativeTools = true;
            runtime.Initialize(config);
            if (!runtime.Has(ProviderCapabilities.TextChat))
                return Failed("Provider does not support text chat.");
            // Do not call orchestration or attach conversation data; responses are inert text.
            runtime.SetEnabledToolCategories([]);
            runtime.SetToolsEnabled(false);
            var response = await runtime.SendChatAsync([new ChatMessage { Role = "user", Content = prompt }],
                timeout.Token).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested)
                return Failed("Provider request timed out.");
            return response.IsSuccess
                ? new(provider.Id, provider.Name, provider.Model, true, response.Content, response.TokensUsed,
                    stopwatch.ElapsedMilliseconds, null)
                : Failed("Provider request failed.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed("Provider request timed out or was cancelled.");
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Provider exception text can include sensitive endpoint or credential details.
            return Failed("Provider request failed.");
        }

        ComparisonResult Failed(string message) => new(provider.Id, provider.Name, provider.Model, false,
            string.Empty, 0, stopwatch.ElapsedMilliseconds, message);
    }
}
