using ICities;
using UnityEngine;

namespace AIBuilder
{
    /// <summary>
    /// Cities: Skylines mod entry point for AI-assisted district planning and building.
    /// </summary>
    public sealed class AIBuilderMod : IUserMod
    {
        public string Name
        {
            get { return "AI District Builder"; }
        }

        public string Description
        {
            get { return "In-game AI chat, area selection tool, and automated district builder."; }
        }
    }

    /// <summary>
    /// Initializes and tears down the in-game chat UI, area selection overlay, and local HTTP bridge.
    /// </summary>
    public sealed class AIBuilderLoader : LoadingExtensionBase
    {
        public override void OnLevelLoaded(LoadMode mode)
        {
            base.OnLevelLoaded(mode);
            if (mode != LoadMode.LoadGame && mode != LoadMode.NewGame)
            {
                return;
            }

            AreaSelectTool.EnsureRegistered();
            SelectionOverlayRenderer.EnsureRegistered();
            ChatWindowUI.Create();
            InfrastructureWatchdog.Create();
            BridgeServer.Start();
            OllamaClient.EnsureOllamaRunningAsync();
            Debug.Log("[AIBuilder] Mod initialized cleanly.");
        }

        public override void OnLevelUnloading()
        {
            base.OnLevelUnloading();
            BridgeServer.Stop();
            InfrastructureWatchdog.DestroyWatchdog();
            ChatWindowUI.DestroyUI();
            AreaSelectTool.ClearSelection();
            Debug.Log("[AIBuilder] Mod unloaded.");
        }
    }
}
