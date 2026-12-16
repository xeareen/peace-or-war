using LudeonTK;

namespace PeaceOrWar
{
    /// <summary>
    /// Dev-mode entry points: open the debug menu (Dev mode on) and pick Debug actions,
    /// category "PeaceOrWar". Command-line equivalents (-peaceorwar-server / -peaceorwar-connect=host:port)
    /// exist so verify scripts can drive two instances without clicking.
    /// </summary>
    public static class DebugMenu
    {
        [DebugAction("PeaceOrWar", "Start server", allowedGameStates = AllowedGameStates.Entry | AllowedGameStates.Playing)]
        public static void StartServer()
        {
            Net.Session.StartServer(Net.NetProtocol.DefaultPort);
        }

        [DebugAction("PeaceOrWar", "Join localhost", allowedGameStates = AllowedGameStates.Entry | AllowedGameStates.Playing)]
        public static void JoinLocalhost()
        {
            Net.Session.Connect("127.0.0.1", Net.NetProtocol.DefaultPort);
        }

        [DebugAction("PeaceOrWar", "Send my colony map", allowedGameStates = AllowedGameStates.Playing)]
        public static void SendColonyMap()
        {
            MapTransfer.PublishCurrentColony();
        }

        [DebugAction("PeaceOrWar", "Send bundled probe map", allowedGameStates = AllowedGameStates.Entry | AllowedGameStates.Playing)]
        public static void SendMapCargo()
        {
            MapTransfer.PublishBundledCargo();
        }

        [DebugAction("PeaceOrWar", "Hand over my troops", allowedGameStates = AllowedGameStates.Playing)]
        public static void SendTroops()
        {
            MapTransfer.PublishLocalTroops();
        }

    }
}
