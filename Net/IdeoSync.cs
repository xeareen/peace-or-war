using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using RimWorld;
using Verse;

namespace PeaceOrWar.Net
{
    /// <summary>
    /// Carries one player's whole ideoligion to the other ends. A full ideoligion serialises to
    /// ~90 KB, which is over the single-packet cap (65536) — the first version was refused outright
    /// ("refused to send oversized packet"), so it now travels as Kind=="ideo" cargo on the existing
    /// 45/46/47 chunked pipe, which handles any size.
    ///
    /// The user's numbering rule: a joining player's ideo is numbered after every ideo that end
    /// already knows about (the client world is a copy of the host's, so both agree on the base set).
    /// The host is the arbiter: if an incoming id is taken, it moves the copy and everyone converges
    /// on the host's answer. Newcomers ask the host for the whole table (IdIdeoRequest) — the host
    /// has one culture per landing on file, so by the third player both earlier cultures are known.
    /// </summary>
    internal static class IdeoSync
    {
        private const string Prefix = "[PeaceOrWar]";
        private const string LabelPrefix = "IDEO";

        /// <summary>IdeoManager keeps its list private and has no public Add.</summary>
        private static readonly FieldInfo IdeosField = AccessTools.Field(typeof(IdeoManager), "ideos");

        /// <summary>
        /// owner faction id -> that player's ideoligion, as this end actually learned it.
        /// The host is the only one that answers "send me the whole table", and it must answer from
        /// here, NOT from <c>faction.ideos.PrimaryIdeo</c>: on the host, a peer's faction object has
        /// no culture of its own and happily hands back the host's, which would mislabel one
        /// player's culture as another's.
        /// </summary>
        private static readonly Dictionary<int, Ideo> Registry = new Dictionary<int, Ideo>();

        /// <summary>
        /// owner faction id -> sha of the exact bytes this end last accepted (or last shipped) for it.
        /// Comparing ids and names is not enough: a player can keep the same ideo id and name and yet
        /// change a precept, and that edit still has to reach everyone.
        /// </summary>
        private static readonly Dictionary<int, string> RegistrySha = new Dictionary<int, string>();

        // ---- sending ---------------------------------------------------------------------

        /// <summary>Announce this end's own ideoligion (landing finished / host built its colony).</summary>
        internal static void PublishLocal()
        {
            try
            {
                Faction me = Faction.OfPlayerSilentFail;
                if (me == null || me.ideos == null)
                {
                    return;
                }
                Ideo ideo = me.ideos.PrimaryIdeo;
                if (ideo == null)
                {
                    RimLog.Warning(Prefix + " ideo sync: this side has no primary ideo, nothing to send");
                    return;
                }
                int old = ideo.id;
                int next = NextFreeId();
                if (next != old)
                {
                    ideo.id = next;
                    RimLog.Message(Prefix + " ideo sync: local ideo id " + old + " -> " + next + " (after all known)");
                }
                Registry[FactionState.LocalFactionId()] = ideo;
                PublishOne(ideo, FactionState.LocalFactionId());
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " ideo sync publish failed: " + e);
            }
        }

        /// <summary>Ship one ideo through the 45/46/47 pipe as Kind=="ideo".</summary>
        internal static void PublishOne(Ideo ideo, int ownerFactionId)
        {
            if (ideo == null || ownerFactionId == 0)
            {
                return;
            }
            string path = SerializeToFile(ideo);
            if (path == null)
            {
                return;
            }
            string label = LabelPrefix + ownerFactionId;
            string culture = ideo.culture != null ? ideo.culture.defName : "?";
            string sha = CaravanManifestSync.ShaHex(File.ReadAllBytes(path));
            RegistrySha[ownerFactionId] = sha;
            RimLog.Message(Prefix + " ideo sync: shipping owner=" + ownerFactionId + " id=" + ideo.id +
                           " name=" + (ideo.name ?? "") + " memes=" + (ideo.memes != null ? ideo.memes.Count : 0) +
                           " precepts=" + (ideo.PreceptsListForReading != null ? ideo.PreceptsListForReading.Count : 0) +
                           " culture=" + culture + " bytes=" + (new FileInfo(path).Length) + " sha=" + sha);
            // PublishFile wants a content kind; "ideo" is the new one.
            MapTransfer.PublishFile(path, label, "", "ideo", -1);
        }

        /// <summary>
        /// Ask the host for every player culture it has on file, and let the receiver fill in
        /// whatever is missing. Called on handshake (covers "I was offline when someone joined") and
        /// again right after landing.
        /// </summary>
        internal static void RequestAll()
        {
            try
            {
                if (!Session.IsClient || !Session.HandshakeOk)
                {
                    return;
                }
                if (Current.Game == null || Find.IdeoManager == null)
                {
                    // Too early to receive cultures: nothing could be registered yet. The post-landing
                    // call asks again, so this is a postponement, not a loss.
                    RimLog.Message(Prefix + " ideo sync: culture table request postponed (no ideo manager yet)");
                    return;
                }
                Session.SendToHost(NetCodec.IdIdeoRequest, new IdeoRequest
                {
                    FactionId = FactionState.LocalFactionId(),
                });
                RimLog.Message(Prefix + " ideo sync: asked host for the whole culture table");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " ideo sync request failed: " + e);
            }
        }

        /// <summary>Host: hand every culture it has on file to the newcomer.</summary>
        internal static void HandleRequest(NetPeer peer, IdeoRequest request)
        {
            try
            {
                if (!Session.IsServer || request == null)
                {
                    return;
                }
                // The host does not always go through Landing (it may load an existing colony), so its
                // own culture is not necessarily in the table yet. Put it there before answering.
                EnsureLocalRegistered();
                int sent = 0;
                foreach (KeyValuePair<int, Ideo> pair in Registry)
                {
                    if (pair.Value == null || pair.Key == 0)
                    {
                        continue;
                    }
                    PublishOne(pair.Value, pair.Key);
                    sent++;
                }
                RimLog.Message(Prefix + " ideo sync: request from faction=" + request.FactionId +
                               " answered with " + sent + " cultures from the registry");
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " ideo sync request handling failed: " + e);
            }
        }

        /// <summary>
        /// Host: put the host's own culture in the table even when it never went through Landing
        /// (loading an existing colony skips it). Its id is left alone — the host is the baseline.
        /// </summary>
        private static void EnsureLocalRegistered()
        {
            if (Current.Game == null)
            {
                return;
            }
            int me = FactionState.LocalFactionId();
            if (me == 0 || Registry.ContainsKey(me))
            {
                return;
            }
            Faction faction = Faction.OfPlayerSilentFail;
            if (faction == null || faction.ideos == null)
            {
                return;
            }
            Ideo ideo = faction.ideos.PrimaryIdeo;
            if (ideo == null)
            {
                return;
            }
            Registry[me] = ideo;
            RimLog.Message(Prefix + " ideo sync: host put its own culture in the table id=" + ideo.id +
                           " name=" + (ideo.name ?? ""));
        }

        // ---- receiving -------------------------------------------------------------------

        /// <summary>Called from CaravanManifestSync when a Kind=="ideo" payload is complete.</summary>
        internal static void AcceptPayload(byte[] bytes, int senderFactionId, string label, int revision, string sha)
        {
            try
            {
                if (bytes == null || bytes.Length == 0)
                {
                    return;
                }
                int owner = OwnerOf(label, senderFactionId);
                string identity = string.IsNullOrEmpty(sha) ? CaravanManifestSync.ShaHex(bytes) : sha;
                string seen;
                if (RegistrySha.TryGetValue(owner, out seen) && seen == identity)
                {
                    RimLog.Message(Prefix + " ideo sync: owner=" + owner + " sha=" + identity +
                                   " already on file (skip)");
                    return;
                }
                Ideo remote = Deserialize(bytes);
                if (remote == null)
                {
                    RimLog.Error(Prefix + " ideo sync: could not rebuild payload label=" + label);
                    return;
                }
                string name = remote.name ?? "";
                Ideo known;
                Registry.TryGetValue(owner, out known);
                Ideo existing = FindIdeo(remote.id);
                bool moved = false;
                int wanted = remote.id;
                if (existing != null && existing != known)
                {
                    wanted = NextFreeId();
                    moved = true;
                    RimLog.Warning(Prefix + " ideo sync: id " + remote.id + " taken by '" + (existing.name ?? "") +
                                   "', moving '" + name + "' (owner=" + owner + ") to " + wanted);
                }
                remote.id = wanted;
                if (!Register(remote))
                {
                    // Nothing landed in the ideo table, so do not mark it as "on file" — the next
                    // RequestAll must bring it again.
                    RimLog.Warning(Prefix + " ideo sync: owner=" + owner + " not stored (no ideo table yet)");
                    return;
                }
                Registry[owner] = remote;
                RegistrySha[owner] = identity;
                RimLog.Message(Prefix + " ideo sync: registered owner=" + owner + " id=" + wanted + " name=" + name +
                               " memes=" + (remote.memes != null ? remote.memes.Count : 0) +
                               " precepts=" + (remote.PreceptsListForReading != null ? remote.PreceptsListForReading.Count : 0) +
                               " moved=" + moved + " sha=" + identity + " table=" + Registry.Count);
                // No relay here on purpose: CaravanManifestSync.HandleHeader already calls Relay()
                // for every payload, so the host is broadcasting this to all ends a moment ago.
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " ideo sync accept failed: " + e);
            }
        }

        private static int OwnerOf(string label, int fallback)
        {
            if (!string.IsNullOrEmpty(label) && label.StartsWith(LabelPrefix, StringComparison.Ordinal))
            {
                int id;
                if (int.TryParse(label.Substring(LabelPrefix.Length), out id))
                {
                    return id;
                }
            }
            return fallback;
        }

        // ---- ideo table plumbing ---------------------------------------------------------

        /// <summary>Next id after every ideo this end knows about — the user's "顺延" rule.</summary>
        internal static int NextFreeId()
        {
            int max = 0;
            List<Ideo> all = AllIdeos();
            if (all != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    Ideo ideo = all[i];
                    if (ideo != null && ideo.id + 1 > max)
                    {
                        max = ideo.id + 1;
                    }
                }
            }
            return max;
        }

        private static Ideo FindIdeo(int id)
        {
            List<Ideo> all = AllIdeos();
            if (all == null)
            {
                return null;
            }
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] != null && all[i].id == id)
                {
                    return all[i];
                }
            }
            return null;
        }

        /// <summary>
        /// Every ideo this end knows about. Internal so MapMirror can pre-register them before
        /// loading a fragment: a mirror's pawns carry Scribe_References to Ideo_&lt;id&gt;, and those
        /// only resolve against objects registered in the loader's directory.
        /// </summary>
        internal static List<Ideo> AllIdeos()
        {
            // Find.IdeoManager reads Current.Game.ideoManager and throws when no game is loaded.
            if (Current.Game == null || Find.IdeoManager == null)
            {
                return null;
            }
            return IdeosField == null ? null : IdeosField.GetValue(Find.IdeoManager) as List<Ideo>;
        }

        private static bool Register(Ideo ideo)
        {
            List<Ideo> all = AllIdeos();
            if (all == null)
            {
                RimLog.Error(Prefix + " ideo sync: ideo list not reachable (field renamed?)");
                return false;
            }
            if (!all.Contains(ideo))
            {
                all.Add(ideo);
            }
            try
            {
                ideo.RecachePrecepts();
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " ideo sync: RecachePrecepts failed: " + e.Message);
            }
            try
            {
                Find.IdeoManager.SortIdeos();
            }
            catch (Exception e)
            {
                RimLog.Warning(Prefix + " ideo sync: SortIdeos failed: " + e.Message);
            }
            return true;
        }

        // ---- scribe -----------------------------------------------------------------------

        private static string TempPath(int suffix)
        {
            return Path.Combine(Path.GetTempPath(), "peaceorwar-ideo-sync-" + suffix + ".xml");
        }

        private static string SerializeToFile(Ideo ideo)
        {
            string file = TempPath(ideo.id);
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
                Scribe.saver.InitSaving(file, "peaceorwarIdeoSync");
                Scribe_Deep.Look(ref ideo, "ideo");
                Scribe.saver.FinalizeSaving();
                return file;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " ideo sync serialise failed: " + e);
                return null;
            }
            finally
            {
                Scribe.ForceStop();
            }
        }

        private static string WriteTemp(byte[] bytes)
        {
            try
            {
                string file = TempPath(0);
                File.WriteAllBytes(file, bytes);
                return file;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " ideo sync temp write failed: " + e);
                return null;
            }
        }

        private static Ideo Deserialize(byte[] data)
        {
            string file = WriteTemp(data);
            if (file == null)
            {
                return null;
            }
            try
            {
                Scribe.loader.InitLoading(file);
                Scribe.mode = LoadSaveMode.LoadingVars;
                Ideo ideo = null;
                Scribe_Deep.Look(ref ideo, "ideo");
                Scribe.loader.FinalizeLoading();
                return ideo;
            }
            catch (Exception e)
            {
                RimLog.Error(Prefix + " ideo sync deserialise failed: " + e);
                return null;
            }
            finally
            {
                Scribe.ForceStop();
            }
        }
    }
}
