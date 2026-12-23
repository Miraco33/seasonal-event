// Only the configuration persistence boundary is substituted in offline checks.
namespace Dalamud.Configuration
{
    public interface IPluginConfiguration
    {
        int Version { get; set; }
    }
}

namespace Dalamud.Plugin
{
    public interface IDalamudPluginInterface
    {
        void SavePluginConfig(Configuration.IPluginConfiguration config);
    }

    internal sealed class TestConfigStore : IDalamudPluginInterface
    {
        public string? Saved { get; private set; }

        public void SavePluginConfig(Configuration.IPluginConfiguration config) =>
            Saved = System.Text.Json.JsonSerializer.Serialize(config, config.GetType());
    }
}
