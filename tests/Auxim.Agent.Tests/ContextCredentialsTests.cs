using Auxim.Core.Config;
using Auxim.Core.Runtime;
using Xunit;

namespace Auxim.Agent.Tests;

[CollectionDefinition("Process environment", DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection;

[Collection("Process environment")]
public sealed class ContextCredentialsTests
{
    [Theory]
    [InlineData(null, null, "OPENAI_API_KEY=\"file-provider-key\"", true)]
    [InlineData(null, null, "AUXIM_API_KEY=file-fallback-key", true)]
    [InlineData(" ", null, "AUXIM_API_KEY=file-fallback-key", true)]
    [InlineData(" ", null, "OPENAI_API_KEY=ignored-file-key", false)]
    public async Task CredentialsAreReadWithoutImportingDotEnv(string? primary, string? fallback, string credentialLine, bool hasKey)
    {
        var directory = Directory.CreateTempSubdirectory("auxim-context-credentials-");
        var environment = new Dictionary<string, string?>
        {
            ["AUXIM_HOME"] = directory.FullName,
            ["AUXIM_PROVIDER"] = "local",
            ["AUXIM_BASE_URL"] = null,
            ["OPENAI_API_KEY"] = primary,
            ["AUXIM_API_KEY"] = fallback,
        };
        var previous = environment.ToDictionary(pair => pair.Key, pair => Environment.GetEnvironmentVariable(pair.Key));
        try
        {
            foreach (var (key, value) in environment) Environment.SetEnvironmentVariable(key, value);
            var configPath = Path.Combine(directory.FullName, "config.json");
            ConfigLoader.Save(new AuximConfig
            {
                Model = new ModelConfig { Provider = "openai-api" },
                Sandbox = new SandboxConfig { Workspace = directory.FullName },
            }, configPath);
            var originalConfig = File.ReadAllText(configPath);
            var envPath = Path.Combine(directory.FullName, ".env");
            var dotEnv = credentialLine + "\nAUXIM_BASE_URL=https://example.test/v1\n";
            File.WriteAllText(envPath, dotEnv);

            var runtime = Assert.IsType<AuximRuntimeService>(AuximApplication.CreateRuntime());
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.RunInContextAsync("check credentials"));

            // Model validation runs after credential resolution, without an HTTP request.
            Assert.Equal(hasKey
                ? "Set config.model.name before using an OpenAI-compatible provider."
                : "AUXIM_API_KEY is required. Run: auxim auth set-api-key", error.Message);
            foreach (var (key, value) in environment) Assert.Equal(value, Environment.GetEnvironmentVariable(key));
            Assert.Equal(originalConfig, File.ReadAllText(configPath));
            Assert.Equal(dotEnv, File.ReadAllText(envPath));
            Assert.False(Directory.Exists(Path.Combine(directory.FullName, "sessions")));
        }
        finally
        {
            foreach (var (key, value) in previous) Environment.SetEnvironmentVariable(key, value);
            directory.Delete(recursive: true);
        }
    }
}
