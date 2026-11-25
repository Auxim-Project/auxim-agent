using Auxim.Core.Config;

namespace Auxim.Agent;

public static class DefaultAgentClientFactory
{
    public static IAgentClient Create(AuximConfig config)
    {
        DotEnvStore.LoadIntoEnvironment();

        var provider = FirstNonEmpty(
            Environment.GetEnvironmentVariable("AUXIM_PROVIDER"),
            config.Model.Provider);
        var model = FirstNonEmpty(Environment.GetEnvironmentVariable("AUXIM_MODEL"), config.Model.Name);
        var baseUrl = FirstNonEmpty(Environment.GetEnvironmentVariable("AUXIM_BASE_URL"), config.Model.BaseUrl);
        return Create(provider, model, baseUrl, useSnapshot: false);
    }

    internal static IAgentClient CreateFromSnapshot(AuximConfig configuration)
    {
        var model = configuration.Model;
        return Create(model.Provider, model.Name, model.BaseUrl, useSnapshot: true);
    }

    private static IAgentClient Create(string provider, string model, string? baseUrl, bool useSnapshot)
    {
        if (string.Equals(provider, "local", StringComparison.OrdinalIgnoreCase)
            || string.Equals(provider, "placeholder", StringComparison.OrdinalIgnoreCase))
        {
            return new EchoAgentClient();
        }

        var keyName = ProviderCatalog.ApiKeyNameForProvider(provider);
        var apiKey = ProviderCatalog.RequiresApiKey(provider)
            ? ResolveApiKey(keyName, useSnapshot)
            : "dummy-local-key";

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "AUXIM_API_KEY is required. Run: auxim auth set-api-key");
        }

        if (string.Equals(model, "placeholder", StringComparison.OrdinalIgnoreCase))
        {
            var modelSetting = useSnapshot ? "config.model.name" : "AUXIM_MODEL or config.model.name";
            throw new InvalidOperationException(
                $"Set {modelSetting} before using an OpenAI-compatible provider.");
        }

        return new OpenAiCompatibleAgentClient(FirstNonEmpty(baseUrl, "https://api.openai.com/v1"), apiKey, model);
    }

    private static string ResolveApiKey(string keyName, bool useSnapshot)
    {
        const string fallbackName = "AUXIM_API_KEY";
        var primary = Environment.GetEnvironmentVariable(keyName);
        var fallback = Environment.GetEnvironmentVariable(fallbackName);

        // Legacy already loaded the file into the environment. A context may read
        // its credential here without importing settings into future executions.
        if (useSnapshot && (primary is null || (fallback is null && string.IsNullOrWhiteSpace(primary))))
        {
            var path = ConfigLoader.GetEnvPath();
            if (File.Exists(path))
            {
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                foreach (var line in File.ReadLines(path))
                {
                    var entry = line.AsSpan().Trim();
                    if (entry.IsEmpty || entry[0] == '#') continue;
                    var separator = entry.IndexOf('=');
                    if (separator <= 0) continue;
                    var name = entry[..separator].Trim();
                    if (primary is null && name.Equals(keyName, comparison))
                        primary = ReadCredentialValue(entry[(separator + 1)..]);
                    if (fallback is null && name.Equals(fallbackName, comparison))
                        fallback = ReadCredentialValue(entry[(separator + 1)..]);
                    if (!string.IsNullOrWhiteSpace(primary) || (primary is not null && fallback is not null)) break;
                }
            }
        }

        return FirstNonEmpty(primary, fallback);
    }

    private static string ReadCredentialValue(ReadOnlySpan<char> value)
    {
        value = value.Trim();
        return value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? value[1..^1].ToString().Replace("\\\"", "\"").Replace("\\\\", "\\")
            : value.ToString();
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return "";
    }
}
