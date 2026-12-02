using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

[HarmonyPatch]
internal static class LanPlatformLobbyIsolationPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(SteamMatchmaking), "OnJoinedSession");
        yield return AccessTools.Method(typeof(CrossplayLobbyManager), "Update");
    }

    private static bool Prefix()
    {
        // Joining by IP already registers actors; Steam would start a second lobby handshake.
        return !(LanModPlugin.LanActive && LanModPlugin.GameRoomReady && PhotonNetwork.offlineMode);
    }
}
