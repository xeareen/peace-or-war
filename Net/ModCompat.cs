using System;
using System.Reflection;
using Verse;

namespace PeaceOrWar.Net
{
    // Some mods cache statics and clear them from a patch on Game.ClearCaches().
    // On a client that builds its first map in-session, InitNewGame() clears the
    // caches after those mods already ran their one-time GameStart(), so their
    // static managers stay null and every thought recalc throws.
    //
    // Oberonia (OARK) keeps one manager instance in two places: the static
    // SpecialGlobalEventManager.Instance and the component field
    // GameComponent_OberoniaAurea.specialGlobalEventManager. Its own
    // EnsureComponentsInit() only creates the manager when that field is null,
    // and the manager ctor calls ValidateSingleton(Instance) which throws when a
    // static instance already exists. So the repair is:
    //   1) if Instance == null but the component field is not null, point the
    //      static back at the existing instance (keeps birthday/xmas state);
    //   2) otherwise clear the field and let EnsureComponentsInit() create it,
    //      so static and field are the same object.
    // Poll() repeats the check, because any later ClearCaches nulls it again.
    internal static class ModCompat
    {
        private const string ComponentTypeName = "OberoniaAurea.GameComponent_OberoniaAurea";
        private const string ManagerTypeName = "OberoniaAurea.SpecialGlobalEventManager";
        private const string FieldName = "specialGlobalEventManager";

        private static long _lastCheckMs;
        private static bool _managerMissingLogged;

        internal static void ReinitAfterMapBuild()
        {
            _lastCheckMs = 0;
            EnsureOberoniaManager("map built");
        }

        internal static void Poll()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - _lastCheckMs < 2000)
            {
                return;
            }
            _lastCheckMs = now;
            EnsureOberoniaManager("poll");
        }

        private static void EnsureOberoniaManager(string why)
        {
            try
            {
                Game game = Current.Game;
                if (game == null || game.components == null)
                {
                    return;
                }
                GameComponent comp = null;
                for (int i = 0; i < game.components.Count; i++)
                {
                    GameComponent c = game.components[i];
                    if (c != null && c.GetType().FullName == ComponentTypeName)
                    {
                        comp = c;
                        break;
                    }
                }
                if (comp == null)
                {
                    return;
                }

                Type compType = comp.GetType();
                PropertyInfo instanceProp = FindStaticInstance(compType.Assembly);
                if (instanceProp == null)
                {
                    if (!_managerMissingLogged)
                    {
                        _managerMissingLogged = true;
                        RimLog.Message(Bootstrap.Prefix + " compat: Oberonia manager type not found");
                    }
                    return;
                }

                object current = instanceProp.GetValue(null, null);
                if (current != null)
                {
                    return;
                }

                FieldInfo field = compType.GetField(FieldName,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field == null)
                {
                    RimLog.Message(Bootstrap.Prefix + " compat: Oberonia has no " + FieldName + " field");
                    return;
                }

                object existing = field.GetValue(comp);
                if (existing != null)
                {
                    try
                    {
                        instanceProp.SetValue(null, existing, null);
                        RimLog.Message(Bootstrap.Prefix + " compat: Oberonia static restored from component field (" + why + ")");
                        return;
                    }
                    catch (Exception setEx)
                    {
                        RimLog.Message(Bootstrap.Prefix + " compat: Oberonia static set failed: " + setEx.GetType().Name);
                    }
                }

                field.SetValue(comp, null);
                MethodInfo init = compType.GetMethod("EnsureComponentsInit",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (init == null)
                {
                    RimLog.Message(Bootstrap.Prefix + " compat: Oberonia has no EnsureComponentsInit");
                    return;
                }
                init.Invoke(comp, null);
                RimLog.Message(Bootstrap.Prefix + " compat: Oberonia manager recreated via EnsureComponentsInit (" + why + ")");
            }
            catch (Exception e)
            {
                Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                RimLog.Message(Bootstrap.Prefix + " compat: Oberonia repair failed " + inner.GetType().Name + ": " + inner.Message);
            }
        }

        private static PropertyInfo FindStaticInstance(Assembly assembly)
        {
            try
            {
                Type manager = assembly.GetType(ManagerTypeName, false);
                if (manager == null)
                {
                    return null;
                }
                return manager.GetProperty("Instance",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
