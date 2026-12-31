using System;
using System.Collections.Generic;
using System.IO;
using JalopyCoop.Net;
using UnityEngine;

namespace JalopyCoop.Sync
{
    /// <summary>
    /// MVP 4a: itens (chave, peças do motor, objetos soltos, porta-malas).
    ///
    /// Ids: os dois jogos carregam o mesmo save, então os itens nascem nos mesmos lugares. O host manda a lista
    /// (id, nome, posição) e o tio casa cada id com o item dele de mesmo nome mais perto. Mesmo para os encaixes
    /// (HoldingLogicC: ignição, motor, espelho...).
    ///
    /// Quem mexe no item é o dono naquele momento: manda "peguei", a posição na mão e onde o item foi parar
    /// (encaixe, porta-malas ou solto no chão). O outro lado repete: tira o item do encaixe, segue a posição e,
    /// no fim, encaixa com a lógica do próprio jogo (ObjectPickupC.DropOff), então a chave na ignição liga o carro
    /// e a peça no motor conta no desempenho.
    ///
    /// Os dois pegam o mesmo item quase juntos: o host fica com ele e o tio solta (GiveUp).
    /// O tio sai com um item na mão: o host põe o item no lugar dele ou no chão (LeaveHere).
    /// </summary>
    public class ItemSync : MonoBehaviour
    {
        public static ItemSync Instance { get; private set; }

        private const float PoseInterval = 0.1f;   // 10x/s
        private const float MatchDistance = 0.6f;  // metros

        // ids casados
        private readonly Dictionary<int, ObjectPickupC> items = new Dictionary<int, ObjectPickupC>();
        private readonly Dictionary<ObjectPickupC, int> itemIds = new Dictionary<ObjectPickupC, int>();
        private readonly Dictionary<int, HoldingLogicC> drops = new Dictionary<int, HoldingLogicC>();
        private readonly Dictionary<HoldingLogicC, int> dropIds = new Dictionary<HoldingLogicC, int>();
        private bool ready;
        /// <summary>Ids casados (host: lista enviada; tio: lista recebida).</summary>
        public bool Ready { get { return ready; } }

        private readonly Dictionary<int, Entry> entries = new Dictionary<int, Entry>(); // nome/posição de cada id (para recasar)
        private float inGameFor;
        private float addTimer;
        private float goneTimer;
        private readonly HashSet<int> gone = new HashSet<int>();
        private int nextItemId, nextDropId; // host: só sobem; id reaproveitado de um item que sumiu vira "fantasma" no outro jogo
        private bool hostPendingManifest;
        private float helloTimer;
        private float poseTimer;

        // itens do jogador local
        private readonly HashSet<ObjectPickupC> heldLocal = new HashSet<ObjectPickupC>();
        private readonly HashSet<ObjectPickupC> warnedNoId = new HashSet<ObjectPickupC>();
        private readonly HashSet<int> warnedMissing = new HashSet<int>();
        private class Released { public float t; public float still; }
        private readonly Dictionary<ObjectPickupC, Released> released = new Dictionary<ObjectPickupC, Released>();
        private readonly Dictionary<ObjectPickupC, float> yielding = new Dictionary<ObjectPickupC, float>(); // tio: o host pegou junto; vou soltar (desde quando)

        // itens que o outro jogador está mexendo
        private class RemoteItem
        {
            public bool hasPose;
            public bool carSpace;
            public Vector3 pos;
            public Quaternion rot;
            public readonly List<Collider> disabled = new List<Collider>();
        }
        private readonly Dictionary<ObjectPickupC, RemoteItem> remote = new Dictionary<ObjectPickupC, RemoteItem>();

        private void Awake() { Instance = this; }

        private void Start()
        {
            var net = CoopNet.Instance;
            net.OnReliableData += OnReliableData;
            net.OnConnectionChanged += connected => { if (!connected) ResetAll(); };
        }

        // ================= laço =================

        private void Update()
        {
            var net = CoopNet.Instance;
            if (net == null || !net.Connected || !GameRefs.InGame) { inGameFor = 0f; return; }
            inGameFor += Mathf.Min(Time.unscaledDeltaTime, Time.maximumDeltaTime); // travado carregando não conta

            // Espera o save terminar de carregar: o jogo recria peças do motor logo depois de entrar.
            if (net.Mode == CoopMode.Client && !ready && inGameFor > 4f && JoinSync.WorldReady)
            {
                helloTimer -= Time.unscaledDeltaTime;
                if (helloTimer <= 0f)
                {
                    helloTimer = 5f;
                    net.SendReliable(Msg.ItemHello, w => { });
                }
            }
            if (net.Mode == CoopMode.Host && hostPendingManifest && inGameFor > 4f) // cena recém-carregada: espera o save montar o carro
            {
                hostPendingManifest = false;
                SendManifest();
            }
            if (ready)
            {
                goneTimer += Time.unscaledDeltaTime;
                if (goneTimer >= 1f) { goneTimer = 0f; CheckGone(); }
            }
            if (net.Mode == CoopMode.Host && ready)
            {
                addTimer += Time.unscaledDeltaTime;
                if (addTimer >= 3f) { addTimer = 0f; SendNewItems(); }
            }
            if (!ready) return;

            try
            {
                GiveUpItems();
                TrackLocal();
                UpdateRemote();
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("ItemSync: " + e);
            }
        }

        // ================= ids (lista do host) =================

        private static Transform Car { get { return GameRefs.Car; } }

        private static List<T> SceneObjects<T>() where T : Component
        {
            var list = new List<T>();
            foreach (var o in Resources.FindObjectsOfTypeAll<T>())
            {
                if (o == null || o.hideFlags != HideFlags.None) continue;
                if (!o.gameObject.scene.IsValid()) continue; // prefab, não está na cena
                list.Add(o);
            }
            return list;
        }

        /// <summary>
        /// Nome para casar ids: o que o Start do ObjectPickupC vai pôr. A roda com o parafuso apertado nasce desligada e ainda
        /// tem o nome do prefab ("Road_Tyre_1(Clone)"); ao soltar o parafuso o Start roda e ela vira "Wheel".
        /// </summary>
        private static string NameOf(Component c)
        {
            var op = c as ObjectPickupC;
            if (op == null) return c.name;
            if (op.isEngineComponent || !string.IsNullOrEmpty(op.engineString)) return op.engineString ?? "";
            return op.name.Replace("(Clone)", "").Trim();
        }

        /// <summary>Posição para casar ids: no espaço do carro se o objeto está no carro, senão no mundo.</summary>
        private static void KeyPos(Transform t, out bool carSpace, out Vector3 pos)
        {
            var car = Car;
            if (car != null && t.IsChildOf(car)) { carSpace = true; pos = car.InverseTransformPoint(t.position); }
            else { carSpace = false; pos = t.position; }
        }

        /// <summary>
        /// HOST: itens que nasceram depois da lista (rota, cidade, loja, caixas). Ganham ids novos (os antigos
        /// não mudam) e vão para o tio, que casa pelo nome e posição (o mundo é sorteado igual: SeededRandom).
        /// </summary>
        private void SendNewItems()
        {
            var fresh = new List<ObjectPickupC>();
            foreach (var op in SceneObjects<ObjectPickupC>()) if (!itemIds.ContainsKey(op)) fresh.Add(op);
            var freshDrops = new List<HoldingLogicC>();
            foreach (var hl in SceneObjects<HoldingLogicC>()) if (!dropIds.ContainsKey(hl)) freshDrops.Add(hl);
            if (fresh.Count == 0 && freshDrops.Count == 0) return;

            var itemEntries = new List<Entry>();
            foreach (var op in fresh)
            {
                var e = new Entry { id = nextItemId++, name = NameOf(op) };
                KeyPos(op.transform, out e.carSpace, out e.pos);
                items[e.id] = op; itemIds[op] = e.id; entries[e.id] = e;
                itemEntries.Add(e);
            }
            var dropEntries = new List<Entry>();
            foreach (var hl in freshDrops)
            {
                var e = new Entry { id = nextDropId++, name = hl.name };
                KeyPos(hl.transform, out e.carSpace, out e.pos);
                drops[e.id] = hl; dropIds[hl] = e.id;
                dropEntries.Add(e);
            }
            CoopNet.Instance.SendReliable(Msg.ItemAdd, w => { WriteEntryList(w, itemEntries); WriteEntryList(w, dropEntries); });
            Plugin.Log.LogInfo("Itens: " + itemEntries.Count + " itens e " + dropEntries.Count + " encaixes novos mandados ao tio.");
        }

        private static void WriteEntryList(BinaryWriter w, List<Entry> list)
        {
            w.Write(list.Count);
            foreach (var e in list) { w.Write(e.id); w.Write(e.name); w.Write(e.carSpace); NetIO.Put(w, e.pos); w.Write(-1); }
        }

        /// <summary>TIO: itens novos do host. Casa agora o que já existe aqui; o resto casa quando for usado (GetItem).</summary>
        private void ReceiveNewItems(BinaryReader r)
        {
            var newItems = ReadEntries(r);
            var newDrops = ReadEntries(r);
            foreach (var e in newItems) { entries[e.id] = e; gone.Remove(e.id); }
            var unusedItems = new List<ObjectPickupC>();
            foreach (var op in SceneObjects<ObjectPickupC>()) if (!itemIds.ContainsKey(op)) unusedItems.Add(op);
            var unusedDrops = new List<HoldingLogicC>();
            foreach (var hl in SceneObjects<HoldingLogicC>()) if (!dropIds.ContainsKey(hl)) unusedDrops.Add(hl);
            int a = Match(newItems, unusedItems, items, itemIds);
            int b = Match(newDrops, unusedDrops, drops, dropIds);
            Plugin.Log.LogInfo("Itens: novos do host casados " + a + "/" + newItems.Count + " itens e " + b + "/" + newDrops.Count + " encaixes.");
        }

        /// <summary>Item com id que foi destruído aqui (vendido, gasto): o outro lado apaga o mesmo.</summary>
        private void CheckGone()
        {
            // logo depois de casar a lista o jogo ainda recria peças (save carregando): isso não é "item vendido"
            if (inGameFor < 15f || Time.realtimeSinceStartup - readyAt < 15f) return;
            List<int> dead = null;
            foreach (var kv in items)
            {
                if (kv.Value != null || gone.Contains(kv.Key)) continue;
                (dead ?? (dead = new List<int>())).Add(kv.Key);
            }
            if (dead == null) return;
            foreach (var id in dead)
            {
                gone.Add(id);
                items.Remove(id);
                entries.Remove(id); // não recasar com outro objeto
                int gid = id;
                CoopNet.Instance.SendReliable(Msg.ItemGone, w => w.Write(gid));
            }
            Plugin.Log.LogInfo("Itens: " + dead.Count + " item(ns) sumiram aqui; avisei o outro jogador.");
        }

        private void ApplyGone(int id)
        {
            if (!gone.Add(id)) return;
            ObjectPickupC op;
            if (items.TryGetValue(id, out op) && op != null)
            {
                itemIds.Remove(op);
                remote.Remove(op);
                Plugin.Log.LogInfo("Itens: " + op.name + " sumiu no outro jogo (vendido/gasto); apagando aqui.");
                Destroy(op.gameObject);
            }
            items.Remove(id);
            entries.Remove(id);
        }

        private void SendManifest()
        {
            if (!GameRefs.InGame) { hostPendingManifest = true; return; }
            ClearIds();
            var localItems = SceneObjects<ObjectPickupC>();
            var localDrops = SceneObjects<HoldingLogicC>();
            for (int i = 0; i < localItems.Count; i++)
            {
                items[i] = localItems[i]; itemIds[localItems[i]] = i;
                var e = new Entry { id = i, name = NameOf(localItems[i]) };
                KeyPos(localItems[i].transform, out e.carSpace, out e.pos);
                entries[i] = e;
            }
            for (int i = 0; i < localDrops.Count; i++) { drops[i] = localDrops[i]; dropIds[localDrops[i]] = i; }
            nextItemId = localItems.Count; nextDropId = localDrops.Count;

            CoopNet.Instance.SendReliable(Msg.ItemManifest, w =>
            {
                WriteEntries(w, localItems);
                WriteEntries(w, localDrops);
            });
            ready = true;
            Plugin.Log.LogInfo("Itens: lista enviada ao tio (" + localItems.Count + " itens, " + localDrops.Count + " encaixes).");
        }

        private static void WriteEntries<T>(BinaryWriter w, List<T> list) where T : Component
        {
            w.Write(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                bool carSpace; Vector3 pos;
                KeyPos(list[i].transform, out carSpace, out pos);
                w.Write(i);
                w.Write(NameOf(list[i]));
                w.Write(carSpace);
                NetIO.Put(w, pos);
                var op = list[i] as ObjectPickupC;
                w.Write(op != null && op.gameObject.activeInHierarchy ? op.objectID : -1); // -1: o tio não cria se faltar
            }
        }

        private struct Entry { public int id; public string name; public bool carSpace; public Vector3 pos; public int objectId; }

        private static List<Entry> ReadEntries(BinaryReader r)
        {
            int n = r.ReadInt32();
            var list = new List<Entry>(n);
            for (int i = 0; i < n; i++)
            {
                var e = new Entry();
                e.id = r.ReadInt32();
                e.name = r.ReadString();
                e.carSpace = r.ReadBoolean();
                e.pos = NetIO.GetVector3(r);
                e.objectId = r.ReadInt32();
                list.Add(e);
            }
            return list;
        }

        private void ReceiveManifest(BinaryReader r)
        {
            var hostItems = ReadEntries(r);
            var hostDrops = ReadEntries(r);
            ClearIds();
            foreach (var e in hostItems) entries[e.id] = e;
            int okItems = Match(hostItems, SceneObjects<ObjectPickupC>(), items, itemIds, true);
            int okDrops = Match(hostDrops, SceneObjects<HoldingLogicC>(), drops, dropIds);
            RemoveExtras(hostItems.Count);
            var created = CreateMissing(hostItems);
            ready = true;
            readyAt = Time.realtimeSinceStartup;
            Plugin.Log.LogInfo("Itens: casados " + okItems + "/" + hostItems.Count + " itens e " + okDrops + "/" + hostDrops.Count + " encaixes.");
            AskDifferent(hostItems, created);
            CoopNet.Instance.SendReliable(Msg.JoinReady); // agora o resto do que o host já fez (JoinSync)
        }

        private float readyAt;

        /// <summary>
        /// TIO: itens soltos ou guardados que o host não tem mais (vendidos, gastos antes de o tio conectar). Peça encaixada,
        /// coisa escondida e o que está na mão ficam como estão. Se sobrar demais, o mundo é outro: não mexe.
        /// </summary>
        private void RemoveExtras(int hostCount)
        {
            var cam = GameRefs.Cam;
            var drag = cam != null ? cam.GetComponent<DragRigidbodyC>() : null;
            var extra = new List<ObjectPickupC>();
            foreach (var op in SceneObjects<ObjectPickupC>())
            {
                if (itemIds.ContainsKey(op) || !op.gameObject.activeInHierarchy) continue;
                if (op.placedAt != null || op.isInEngine || op.connectedTo != null) continue;
                if (op.transform.parent != null && op.transform.parent.GetComponent<HoldingLogicC>() != null) continue;
                if (drag != null && (drag.isHolding1 == op.gameObject || drag.isHolding2 == op.gameObject || drag.isHolding3 == op.gameObject)) continue;
                if (HasMatchedChild(op)) continue; // levaria junto um item que o host tem
                extra.Add(op);
            }
            if (extra.Count == 0) return;
            var names = new List<string>();
            foreach (var op in extra) if (names.Count < 12) names.Add(op.name);
            if (extra.Count > 10 + hostCount / 4)
            {
                Plugin.Log.LogWarning("Itens: " + extra.Count + " itens aqui que o host não tem (demais: o mundo parece outro, não mexi): " + string.Join(", ", names.ToArray()));
                return;
            }
            foreach (var op in extra)
            {
                if (op == null) continue;
                if (op.inventoryPlacedAt != null) ReleaseFromPlacement(op);
                Destroy(op.gameObject);
            }
            Plugin.Log.LogInfo("Itens: tirei " + extra.Count + " que o host não tem mais: " + string.Join(", ", names.ToArray()));
        }

        private bool HasMatchedChild(ObjectPickupC op)
        {
            foreach (var c in op.GetComponentsInChildren<ObjectPickupC>(true)) if (c != op && itemIds.ContainsKey(c)) return true;
            return false;
        }

        /// <summary>TIO: cria os itens que o host tem e aqui não existem (ex.: peças compradas antes de o tio conectar).</summary>
        private HashSet<int> CreateMissing(List<Entry> hostItems)
        {
            var done = new HashSet<int>();
            var missing = new List<Entry>();
            foreach (var e in hostItems)
            {
                ObjectPickupC cur;
                if (e.objectId < 0 || (items.TryGetValue(e.id, out cur) && cur != null)) continue;
                missing.Add(e);
            }
            if (missing.Count == 0) return done;
            if (missing.Count > 10 + hostItems.Count / 4) { Plugin.Log.LogWarning("Itens: faltam " + missing.Count + " itens do host aqui (demais: não criei)."); return done; }
            var prefabs = new List<ObjectPickupC>();
            foreach (var p in Resources.FindObjectsOfTypeAll<ObjectPickupC>())
                if (p != null && p.transform.parent == null && !p.gameObject.scene.IsValid()) prefabs.Add(p);
            var fail = new List<string>();
            // primeiro os que trazem outro item dentro (o macaco traz a chave de roda): o de dentro não pode ser criado de novo
            var todo = new List<KeyValuePair<Entry, ObjectPickupC>>();
            foreach (var e in missing)
            {
                ObjectPickupC prefab = null;
                foreach (var p in prefabs)
                    if (p.objectID == e.objectId && NameOf(p) == e.name) { prefab = p; break; }
                var kv = new KeyValuePair<Entry, ObjectPickupC>(e, prefab);
                if (prefab != null && prefab.GetComponentsInChildren<ObjectPickupC>(true).Length > 1) todo.Insert(0, kv); else todo.Add(kv);
            }
            foreach (var kv in todo)
            {
                var e = kv.Key; var prefab = kv.Value;
                if (done.Contains(e.id)) continue;
                var car = Car;
                if (prefab == null || (e.carSpace && car == null)) { fail.Add(e.name); continue; }
                // o jornal só existe em inglês (NewspaperC se apaga nos outros idiomas): criado aqui, sumiria e levaria o do host junto
                if (prefab.GetComponent<NewspaperC>() != null && Language.CurrentLanguage() != LanguageCode.EN) continue;
                var go = Instantiate(prefab.gameObject, e.carSpace ? car.TransformPoint(e.pos) : e.pos, Quaternion.identity);
                var op = go.GetComponent<ObjectPickupC>();
                go.name = e.name;
                op.isPurchased = true; // sem isto o Start do jogo procura a loja nos pais e dá erro
                var rb = go.GetComponent<Rigidbody>();
                if (rb != null) rb.isKinematic = true;
                items[e.id] = op; itemIds[op] = e.id;
                done.Add(e.id);
                foreach (var inner in go.GetComponentsInChildren<ObjectPickupC>(true))
                {
                    if (inner == op) continue;
                    inner.isPurchased = true;
                    foreach (var other in missing)
                    {
                        if (done.Contains(other.id) || other.name != NameOf(inner)) continue;
                        items[other.id] = inner; itemIds[inner] = other.id;
                        done.Add(other.id);
                        break;
                    }
                }
            }
            Plugin.Log.LogInfo("Itens: criei " + done.Count + " que faltavam aqui" + (fail.Count > 0 ? "; sem modelo: " + string.Join(", ", fail.ToArray()) : "") + ".");
            return done;
        }

        /// <summary>
        /// TIO, logo depois de casar: o save que o tio carregou é o do último salvamento do host. Item que o host mexeu
        /// depois disso está em outro lugar aqui; pede ao host como ele está agora (o host manda pegar + soltar/encaixar/
        /// guardar, as mensagens de sempre).
        /// </summary>
        private void AskDifferent(List<Entry> hostItems, HashSet<int> created)
        {
            var ids = new List<int>();
            foreach (var e in hostItems)
            {
                ObjectPickupC op;
                if (!items.TryGetValue(e.id, out op) || op == null) continue;
                bool carSpace; Vector3 pos;
                KeyPos(op.transform, out carSpace, out pos);
                if (created.Contains(e.id) || carSpace != e.carSpace || (pos - e.pos).magnitude > 0.2f) ids.Add(e.id);
            }
            if (ids.Count == 0) return;
            CoopNet.Instance.SendReliable(Msg.ItemStateAsk, w => { w.Write(ids.Count); foreach (var id in ids) w.Write(id); });
            Plugin.Log.LogInfo("Itens: " + ids.Count + " item(ns) em lugar diferente do host (mexidos depois do save); pedi como estão.");
        }

        /// <summary>HOST: o tio pediu o estado destes itens. Manda "peguei" + onde o item está agora.</summary>
        private void SendStates(BinaryReader r)
        {
            int n = r.ReadInt32();
            int sent = 0;
            for (int i = 0; i < n; i++)
            {
                var op = GetItem(r.ReadInt32());
                if (op == null || InMyHand(op) || released.ContainsKey(op)) continue; // na mão: vai quando soltar
                Send(Msg.ItemHold, op, w => w.Write(false));
                sent++;
                if (remote.ContainsKey(op))
                {
                    // Os dois pegaram juntos e o tio soltou, mas aqui ele ainda "estava com o item": deixo no lugar e
                    // aviso quando parar, como se eu tivesse largado
                    LeaveHere(op);
                    released[op] = new Released();
                    continue;
                }
                SendSettled(op);
            }
            Plugin.Log.LogInfo("Itens: mandei ao tio como estão " + sent + " item(ns) mexidos depois do save.");
        }

        /// <summary>Onde o item está parado agora: encaixado, guardado ou solto (as mensagens de quando se solta um item).</summary>
        private void SendSettled(ObjectPickupC op)
        {
            var parent = op.transform.parent;
            var hl = parent != null ? parent.GetComponent<HoldingLogicC>() : null;
            int dropId;
            if (hl != null && dropIds.TryGetValue(hl, out dropId)) { Send(Msg.ItemPlace, op, w => w.Write(dropId)); return; }
            if (op.inventoryPlacedAt != null)
            {
                byte where; string slotPath;
                if (SlotOf(op, out where, out slotPath))
                {
                    var lp = op.transform.localPosition; var lr = op.transform.localRotation;
                    Send(Msg.ItemStore, op, w => { WriteCarPose(w, op.transform); w.Write(where); w.Write(slotPath); NetIO.Put(w, lp); NetIO.Put(w, lr); });
                    return;
                }
                if (InCar(op.transform))
                {
                    Send(Msg.ItemStore, op, w => { WriteCarPose(w, op.transform); w.Write(StoreNone); w.Write(""); NetIO.Put(w, Vector3.zero); NetIO.Put(w, Quaternion.identity); });
                    return;
                }
            }
            bool inCar = RestsOnCar(op.transform);
            int layer = op.gameObject.layer;
            Send(Msg.ItemFree, op, w => { WritePose(w, op.transform); w.Write(inCar); w.Write(layer); });
        }

        private static int Match<T>(List<Entry> host, List<T> local, Dictionary<int, T> byId, Dictionary<T, int> idOf, bool farPass = false) where T : Component
        {
            var byName = new Dictionary<string, List<T>>();
            foreach (var o in local)
            {
                List<T> l;
                var name = NameOf(o);
                if (!byName.TryGetValue(name, out l)) { l = new List<T>(); byName[name] = l; }
                l.Add(o);
            }
            var used = new HashSet<T>();
            var missing = new List<string>();
            var leftover = new List<Entry>();
            int ok = 0;
            foreach (var e in host)
            {
                List<T> cands;
                T best = null;
                float bestD = MatchDistance;
                if (byName.TryGetValue(e.name, out cands))
                {
                    foreach (var c in cands)
                    {
                        if (used.Contains(c)) continue;
                        bool carSpace; Vector3 pos;
                        KeyPos(c.transform, out carSpace, out pos);
                        if (carSpace != e.carSpace) continue;
                        float d = (pos - e.pos).magnitude;
                        if (d < bestD) { bestD = d; best = c; }
                    }
                }
                if (best == null) { leftover.Add(e); continue; }
                used.Add(best);
                byId[e.id] = best;
                idOf[best] = e.id;
                ok++;
            }
            // 2ª volta (itens): o host mexeu no item depois do save e ele ficou longe daqui. Casa pelo nome com o que
            // sobrou do mesmo nome (o mais perto); a posição certa vem depois (AskDifferent).
            int far = 0;
            foreach (var e in leftover)
            {
                T best = null;
                List<T> cands;
                if (farPass && byName.TryGetValue(e.name, out cands))
                {
                    float bestD = float.MaxValue;
                    foreach (var c in cands)
                    {
                        if (used.Contains(c)) continue;
                        bool carSpace; Vector3 pos;
                        KeyPos(c.transform, out carSpace, out pos);
                        float d = carSpace == e.carSpace ? (pos - e.pos).magnitude : 1000f;
                        if (d < bestD) { bestD = d; best = c; }
                    }
                }
                if (best == null) { if (missing.Count < 12) missing.Add(e.name); continue; }
                used.Add(best);
                byId[e.id] = best;
                idOf[best] = e.id;
                ok++; far++;
            }
            if (far > 0) Plugin.Log.LogInfo("  casados longe (" + typeof(T).Name + "): " + far + " (mexidos depois do save)");
            if (missing.Count > 0) Plugin.Log.LogInfo("  sem par (" + typeof(T).Name + "): " + string.Join(", ", missing.ToArray()));
            return ok;
        }

        /// <summary>Item do id. Se o objeto foi destruído/recriado pelo jogo (peças ao carregar o save), recasa pelo nome e posição.</summary>
        private ObjectPickupC GetItem(int id)
        {
            ObjectPickupC op;
            if (items.TryGetValue(id, out op) && op != null) return op;
            Entry e;
            if (!entries.TryGetValue(id, out e)) return null;
            op = Nearest(e, 2.5f);
            if (op != null)
            {
                items[id] = op; itemIds[op] = id;
                Plugin.Log.LogInfo("Itens: recasado " + e.name + " (id " + id + ")");
            }
            return op;
        }

        /// <summary>Id de um item local. Sem id: usa um id do mesmo nome que perdeu o objeto ou nunca casou.</summary>
        private bool IdOf(ObjectPickupC op, out int id)
        {
            if (itemIds.TryGetValue(op, out id)) return true;
            bool carSpace; Vector3 pos;
            KeyPos(op.transform, out carSpace, out pos);
            float best = 2.5f; int bestId = -1;
            foreach (var kv in entries)
            {
                var e = kv.Value;
                if (e.name != NameOf(op)) continue;
                ObjectPickupC cur;
                if (items.TryGetValue(e.id, out cur) && cur != null) continue; // id já tem objeto vivo
                float d = e.carSpace == carSpace ? (e.pos - pos).magnitude : 1f; // já está na mão: espaço pode mudar
                if (d < best) { best = d; bestId = e.id; }
            }
            if (bestId < 0) return false;
            id = bestId;
            items[id] = op; itemIds[op] = id;
            Plugin.Log.LogInfo("Itens: recasado " + op.name + " na mão (id " + id + ")");
            return true;
        }

        private ObjectPickupC Nearest(Entry e, float maxDist)
        {
            ObjectPickupC best = null;
            foreach (var c in SceneObjects<ObjectPickupC>())
            {
                if (NameOf(c) != e.name || itemIds.ContainsKey(c)) continue;
                bool carSpace; Vector3 pos;
                KeyPos(c.transform, out carSpace, out pos);
                if (carSpace != e.carSpace) continue;
                float d = (pos - e.pos).magnitude;
                if (d < maxDist) { maxDist = d; best = c; }
            }
            return best;
        }

        // ---------- usado pelo TyreSync ----------

        public bool TryGetId(ObjectPickupC op, out int id)
        {
            id = -1;
            return op != null && IdOf(op, out id);
        }

        public ObjectPickupC Item(int id) { return GetItem(id); }

        /// <summary>Todos os itens com id (cópia: pode iterar à vontade).</summary>
        public List<KeyValuePair<int, ObjectPickupC>> AllItems() { return new List<KeyValuePair<int, ObjectPickupC>>(items); }

        /// <summary>Está na minha mão?</summary>
        internal bool HeldByMe(ObjectPickupC op) { return op != null && InMyHand(op); }

        public bool HeldByOther(ObjectPickupC op) { return op != null && remote.ContainsKey(op); }

        /// <summary>Para de seguir a mão do outro jogador (o jogo assumiu o item: macaco, chave de roda).</summary>
        public void ForgetRemote(ObjectPickupC op, float restoreDelay)
        {
            RemoteItem ri;
            if (op == null || !remote.TryGetValue(op, out ri)) return;
            remote.Remove(op);
            if (restoreDelay <= 0f) RestoreColliders(ri);
            else StartCoroutine(RestoreCollidersLater(ri, restoreDelay));
        }

        private void ClearIds()
        {
            items.Clear(); itemIds.Clear(); drops.Clear(); dropIds.Clear(); entries.Clear(); gone.Clear(); warnedMissing.Clear();
            nextItemId = nextDropId = 0;
        }

        private void ResetAll()
        {
            // Host: o tio saiu com itens na mão; sem isto eles ficavam parados no ar, sem dar para pegar.
            // (No tio não importa: ele volta para o menu.)
            if (GameRefs.InGame && !HostLeaveSync.InHostWorld)
            {
                foreach (var op in new List<ObjectPickupC>(remote.Keys))
                {
                    if (op == null) continue;
                    try { LeaveHere(op); }
                    catch (Exception e) { Plugin.Log.LogError("Itens: largar " + op.name + ": " + e); }
                }
            }
            foreach (var kv in remote) if (kv.Key != null) RestoreColliders(kv.Value);
            remote.Clear();
            heldLocal.Clear();
            released.Clear();
            yielding.Clear();
            ClearIds();
            ready = false;
            hostPendingManifest = false;
            helloTimer = 0f;
        }

        // ================= jogador local =================

        private void TrackLocal()
        {
            var cam = GameRefs.Cam;
            var drag = cam != null ? cam.GetComponent<DragRigidbodyC>() : null;
            if (drag == null) return;

            var now = new HashSet<ObjectPickupC>();
            AddHeld(now, drag.isHolding1);
            AddHeld(now, drag.isHolding2);
            AddHeld(now, drag.isHolding3);

            foreach (var op in now)
            {
                if (heldLocal.Contains(op)) continue;
                released.Remove(op);
                if (yielding.ContainsKey(op)) continue; // o host pegou junto: não é meu
                remote.Remove(op); // se o outro estava mexendo, agora é meu
                Send(Msg.ItemHold, op, w => w.Write(true));
                Plugin.Log.LogInfo("Itens: eu peguei " + op.name);
            }
            foreach (var op in heldLocal)
            {
                if (op == null || now.Contains(op)) continue;
                released[op] = new Released();
            }
            heldLocal.Clear();
            foreach (var op in now) heldLocal.Add(op);

            poseTimer += Time.unscaledDeltaTime;
            if (poseTimer < PoseInterval) return;
            poseTimer = 0f;

            foreach (var op in heldLocal) if (!yielding.ContainsKey(op)) Send(Msg.ItemPose, op, w => WritePose(w, op.transform));

            var done = new List<ObjectPickupC>();
            foreach (var kv in released)
            {
                var op = kv.Key;
                var rel = kv.Value;
                if (op == null) { done.Add(op); continue; }
                rel.t += PoseInterval;

                if (TyreSync.Instance != null && TyreSync.Instance.OnLocalRelease(op)) { done.Add(op); continue; }

                var parent = op.transform.parent;
                var hl = parent != null ? parent.GetComponent<HoldingLogicC>() : null;
                int dropId;
                if (hl != null && dropIds.TryGetValue(hl, out dropId))
                {
                    Send(Msg.ItemPlace, op, w => w.Write(dropId));
                    Plugin.Log.LogInfo("Itens: eu encaixei " + op.name + " em " + hl.name);
                    done.Add(op);
                    continue;
                }
                if (op.inventoryPlacedAt != null)
                {
                    if (rel.t < 0.5f) continue; // espera a animação de guardar
                    byte where; string slotPath;
                    if (SlotOf(op, out where, out slotPath))
                    {
                        // Manda QUAL espaço: o outro lado guarda no mesmo e marca como ocupado (antes os itens podiam
                        // ficar um dentro do outro: o outro jogo achava o espaço livre).
                        var lp = op.transform.localPosition; var lr = op.transform.localRotation;
                        Send(Msg.ItemStore, op, w => { WriteCarPose(w, op.transform); w.Write(where); w.Write(slotPath); NetIO.Put(w, lp); NetIO.Put(w, lr); });
                        Plugin.Log.LogInfo("Itens: eu guardei " + op.name + " (" + op.inventoryPlacedAt.name + (where == StoreHome ? ", depósito de casa" : where == StoreItem ? ", " + ContainerOf(op.inventoryPlacedAt).name : "") + ")");
                        done.Add(op);
                        continue;
                    }
                    if (!InCar(op.transform))
                    {
                        // Depósito de casa ou cesta que não deu para achar: não é o porta-malas, então vai solto no lugar
                        // (sem ficar preso ao carro).
                        int hlayer = op.gameObject.layer;
                        Send(Msg.ItemFree, op, w => { WritePose(w, op.transform); w.Write(false); w.Write(hlayer); });
                        Plugin.Log.LogInfo("Itens: eu guardei " + op.name + " fora do carro (" + op.inventoryPlacedAt.name + "); vai solto no lugar");
                        done.Add(op);
                        continue;
                    }
                    Send(Msg.ItemStore, op, w => { WriteCarPose(w, op.transform); w.Write(StoreNone); w.Write(""); NetIO.Put(w, Vector3.zero); NetIO.Put(w, Quaternion.identity); });
                    Plugin.Log.LogInfo("Itens: eu guardei " + op.name + " (" + op.inventoryPlacedAt.name + ")");
                    done.Add(op);
                    continue;
                }
                var rb = op.GetComponent<Rigidbody>();
                bool moving = rb != null && !rb.isKinematic && (rb.velocity.sqrMagnitude > 0.01f || rb.angularVelocity.sqrMagnitude > 0.05f);
                rel.still = moving ? 0f : rel.still + PoseInterval;
                if (rel.still >= 1f || rel.t > 15f)
                {
                    bool inCar = RestsOnCar(op.transform);
                    int layer = op.gameObject.layer;
                    Send(Msg.ItemFree, op, w => { WritePose(w, op.transform); w.Write(inCar); w.Write(layer); });
                    Plugin.Log.LogInfo("Itens: eu soltei " + op.name + " (pai " + (op.transform.parent != null ? op.transform.parent.name : "-") + ")");
                    done.Add(op);
                }
                else
                {
                    Send(Msg.ItemPose, op, w => WritePose(w, op.transform));
                }
            }
            foreach (var op in done) released.Remove(op);
        }

        private const byte StoreNone = 0, StoreCar = 1, StoreHome = 2, StoreItem = 3;

        /// <summary>Item que se carrega e tem espaços dentro (a cesta da loja): o dono deste espaço, ou null.</summary>
        private static ObjectPickupC ContainerOf(Transform slot)
        {
            for (var t = slot; t != null; t = t.parent)
            {
                var box = t.GetComponent<ObjectPickupC>();
                if (box != null) return box;
            }
            return null;
        }

        private static bool InCar(Transform t) { var car = Car; return car != null && t.IsChildOf(car); }

        /// <summary>
        /// Espaço (InventoryRelayC) onde o item está guardado: numa cesta (vale onde a cesta estiver: chão, mão, porta-malas),
        /// no carro ou numa prateleira do depósito de casa.
        /// </summary>
        private static bool SlotOf(ObjectPickupC op, out byte where, out string path)
        {
            where = StoreNone; path = "";
            InventoryLogicC wheelInv;
            int wheelNo = WheelHolder(op.transform.parent, out wheelInv);
            // roda: vale o lugar onde ela está (ao carregar o save o jogo marca todas como se fossem do 1º lugar)
            var slot = wheelNo > 0 ? op.transform.parent : op.inventoryPlacedAt;
            if (slot == null || op.transform.parent != slot || (wheelNo == 0 && slot.GetComponent<InventoryRelayC>() == null)) return false;
            var box = ContainerOf(slot);
            int boxId;
            if (box != null && box != op && Instance != null && Instance.IdOf(box, out boxId))
            {
                where = StoreItem; path = boxId + ":" + PathFrom(box.transform, slot);
                return true;
            }
            if (InHomeStorage(op))
            {
                var hs = HomeStorageClipboardC.Global;
                if (hs == null) return false;
                for (int i = 0; i < hs.storageInventory.Count; i++)
                {
                    var shelf = hs.storageInventory[i];
                    if (shelf == null || !slot.IsChildOf(shelf.transform)) continue;
                    where = StoreHome; path = i + ":" + PathFrom(shelf.transform, slot);
                    return true;
                }
                return false;
            }
            var car = Car;
            if (car == null || !slot.IsChildOf(car)) return false;
            where = StoreCar; path = PathFrom(car, slot);
            return true;
        }

        /// <summary>Caminho nome#n/nome#n (n = qual dos irmãos com o mesmo nome), igual nos dois jogos.</summary>
        internal static string PathFrom(Transform root, Transform t)
        {
            var parts = new List<string>();
            while (t != null && t != root)
            {
                var parent = t.parent;
                int n = 0;
                if (parent != null)
                    for (int i = 0; i < parent.childCount; i++)
                    {
                        var c = parent.GetChild(i);
                        if (c == t) break;
                        if (c.name == t.name) n++;
                    }
                parts.Insert(0, t.name + "#" + n);
                t = parent;
            }
            return string.Join("/", parts.ToArray());
        }

        internal static Transform FollowPath(Transform root, string path)
        {
            var t = root;
            if (string.IsNullOrEmpty(path)) return null;
            foreach (var part in path.Split('/'))
            {
                int hash = part.LastIndexOf('#');
                if (hash < 0) return null;
                string name = part.Substring(0, hash);
                int want;
                if (!int.TryParse(part.Substring(hash + 1), out want)) return null;
                Transform found = null;
                int n = 0;
                for (int i = 0; i < t.childCount; i++)
                {
                    var c = t.GetChild(i);
                    if (c.name != name) continue;
                    if (n == want) { found = c; break; }
                    n++;
                }
                if (found == null) return null;
                t = found;
            }
            return t;
        }

        private static Transform ResolveSlot(byte where, string path)
        {
            if (where == StoreCar) { var car = Car; return car != null ? FollowPath(car, path) : null; }
            if (where == StoreItem)
            {
                int cut = path.IndexOf(':');
                int boxId;
                if (cut < 0 || Instance == null || !int.TryParse(path.Substring(0, cut), out boxId)) return null;
                var box = Instance.GetItem(boxId);
                return box != null ? FollowPath(box.transform, path.Substring(cut + 1)) : null;
            }
            if (where == StoreHome)
            {
                var hs = HomeStorageClipboardC.Global;
                int colon = path.IndexOf(':');
                int idx;
                if (hs == null || colon < 0 || !int.TryParse(path.Substring(0, colon), out idx) || idx < 0 || idx >= hs.storageInventory.Count) return null;
                var shelf = hs.storageInventory[idx];
                return shelf != null ? FollowPath(shelf.transform, path.Substring(colon + 1)) : null;
            }
            return null;
        }

        /// <summary>Lugar de roda (InventoryLogicC.wheelHolder1..4): devolve 1 a 4, ou 0 se não é um.</summary>
        private static int WheelHolder(Transform slot, out InventoryLogicC inv)
        {
            inv = slot != null && slot.parent != null ? slot.parent.GetComponent<InventoryLogicC>() : null;
            if (inv == null) return 0;
            var go = slot.gameObject;
            return go == inv.wheelHolder1 ? 1 : go == inv.wheelHolder2 ? 2 : go == inv.wheelHolder3 ? 3 : go == inv.wheelHolder4 ? 4 : 0;
        }

        private static void SetWheelFree(InventoryLogicC inv, int no, bool free)
        {
            if (no == 1) inv.wheelHolder1Available = free;
            else if (no == 2) inv.wheelHolder2Available = free;
            else if (no == 3) inv.wheelHolder3Available = free;
            else if (no == 4) inv.wheelHolder4Available = free;
        }

        /// <summary>Tem outra roda neste lugar? (o jogo pode ter marcado o lugar errado ao carregar o save)</summary>
        private static bool HasOtherItem(Transform slot, ObjectPickupC op)
        {
            for (int i = 0; i < slot.childCount; i++)
            {
                var o = slot.GetChild(i).GetComponent<ObjectPickupC>();
                if (o != null && o != op) return true;
            }
            return false;
        }

        private static readonly System.Reflection.MethodInfo ModifyWeight =
            HarmonyLib.AccessTools.Method(typeof(InventoryLogicC), "ModifyWeight");

        /// <summary>Guarda como o jogo: no espaço, marcado como ocupado, peso no carro, contagem de espaços.</summary>
        private static bool PlaceInSlot(ObjectPickupC op, Transform slot, Vector3 lp, Quaternion lr)
        {
            InventoryLogicC wheelInv;
            int wheelNo = WheelHolder(slot, out wheelInv);
            var relay = slot.GetComponent<InventoryRelayC>();
            if (relay == null && wheelNo == 0) return false;
            if (wheelNo > 0 ? HasOtherItem(slot, op) : relay.isOccupied) Plugin.Log.LogWarning("Itens: o espaço " + slot.name + " já estava ocupado aqui (guardando " + op.name + " mesmo assim).");
            op.transform.parent = slot;
            op.transform.localPosition = lp;
            op.transform.localRotation = lr;
            var rb = op.GetComponent<Rigidbody>();
            if (rb != null) rb.isKinematic = true;
            int def = LayerMask.NameToLayer("Default");
            foreach (var t in op.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = def;
            foreach (var c in op.GetComponents<Collider>()) { c.isTrigger = true; c.enabled = true; }
            op.inventoryPlacedAt = slot;
            if (wheelNo > 0)
            {
                SetWheelFree(wheelInv, wheelNo, false);
                try { if (ModifyWeight != null) ModifyWeight.Invoke(wheelInv, new object[] { op.transform }); }
                catch (Exception e) { Plugin.Log.LogWarning("Itens: guardar roda aqui: " + e.Message); }
                return true;
            }
            if (Array.IndexOf(MultiSlots, relay.name) >= 0) { try { relay.Occupy(); } catch { } }
            else
            {
                relay.isOccupied = true;
                if (op.dimensionY == 2 && op.dimensionX == 1 && op.dimensionZ == 1 && relay.spaceAbove != null)
                {
                    var above = relay.spaceAbove.GetComponent<InventoryRelayC>();
                    if (above != null) above.isOccupied = true;
                }
            }
            var inv = relay.inventoryBase != null ? relay.inventoryBase.GetComponent<InventoryLogicC>() : null;
            if (inv != null)
            {
                try
                {
                    if (ModifyWeight != null) ModifyWeight.Invoke(inv, new object[] { op.transform }); // só soma no porta-malas (o jogo confere)
                    inv.AvailableSlotCount();
                    inv.UpdateInventory();
                }
                catch (Exception e) { Plugin.Log.LogWarning("Itens: guardar aqui: " + e.Message); }
            }
            return true;
        }

        /// <summary>O outro jogador pôs no balcão o que estava na cesta (o jogo tira direto do espaço): desocupa aqui também.</summary>
        internal void LeaveSlot(ObjectPickupC op)
        {
            if (op == null || op.inventoryPlacedAt == null) return;
            ReleaseFromPlacement(op);
            // a cesta está na mão dele, com a colisão de tudo desligada: a deste volta já, não quando ele largar a cesta
            foreach (var ri in remote.Values)
                for (int i = ri.disabled.Count - 1; i >= 0; i--)
                {
                    var c = ri.disabled[i];
                    if (c == null || !c.transform.IsChildOf(op.transform)) continue;
                    c.enabled = true;
                    ri.disabled.RemoveAt(i);
                }
        }

        /// <summary>O jogo mudou de lugar um item daqui que não estava na mão: avisa como se eu tivesse largado.</summary>
        internal void MovedByGame(ObjectPickupC op)
        {
            if (!ready || op == null || remote.ContainsKey(op) || heldLocal.Contains(op)) return;
            Send(Msg.ItemHold, op, w => w.Write(false));
            released[op] = new Released();
            Plugin.Log.LogInfo("Itens: " + op.name + " saiu da cesta e voltou para a prateleira (compra cancelada).");
        }

        private static bool InHomeStorage(ObjectPickupC op)
        {
            var relay = op.inventoryPlacedAt != null ? op.inventoryPlacedAt.GetComponent<InventoryRelayC>() : null;
            var inv = relay != null && relay.inventoryBase != null ? relay.inventoryBase.GetComponent<InventoryLogicC>() : null;
            if (inv == null) inv = op.inventoryPlacedAt != null ? op.inventoryPlacedAt.GetComponentInParent<InventoryLogicC>() : null;
            return inv != null && inv.isHomeInventory;
        }

        private void AddHeld(HashSet<ObjectPickupC> set, GameObject go)
        {
            if (go == null) return;
            var op = go.GetComponent<ObjectPickupC>();
            if (op == null) return;
            int id;
            if (IdOf(op, out id)) { set.Add(op); return; }
            if (warnedNoId.Add(op)) Plugin.Log.LogWarning("Itens: " + go.name + " está na mão mas não tem id (não sincroniza).");
        }

        private void Send(Msg type, ObjectPickupC op, Action<BinaryWriter> body)
        {
            int id;
            if (!IdOf(op, out id)) return;
            CoopNet.Instance.SendReliable(type, w => { w.Write(id); body(w); });
        }

        // pose: perto do carro vai no espaço do carro (o carro anda e a mensagem chega depois)
        private static void WritePose(BinaryWriter w, Transform t)
        {
            var car = Car;
            bool carSpace = car != null && (t.position - car.position).sqrMagnitude < 12f * 12f;
            w.Write(carSpace);
            if (carSpace)
            {
                NetIO.Put(w, car.InverseTransformPoint(t.position));
                NetIO.Put(w, Quaternion.Inverse(car.rotation) * t.rotation);
            }
            else
            {
                NetIO.Put(w, t.position);
                NetIO.Put(w, t.rotation);
            }
        }

        /// <summary>O item parou em cima do carro (banco, chão do carro, porta-malas)?</summary>
        private static bool RestsOnCar(Transform t)
        {
            var car = Car;
            if (car == null) return false;
            var root = car.root;
            var hits = Physics.RaycastAll(t.position + Vector3.up * 0.05f, Vector3.down, 0.6f, ~0, QueryTriggerInteraction.Ignore);
            Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
            foreach (var hit in hits)
            {
                if (hit.transform.IsChildOf(t)) continue; // o próprio item
                return hit.transform.IsChildOf(root);
            }
            return false;
        }

        private static void WriteCarPose(BinaryWriter w, Transform t)
        {
            var car = Car;
            NetIO.Put(w, car.InverseTransformPoint(t.position));
            NetIO.Put(w, Quaternion.Inverse(car.rotation) * t.rotation);
        }

        // ================= mensagens =================

        private void OnReliableData(Msg type, BinaryReader r)
        {
            try
            {
                switch (type)
                {
                    case Msg.ItemHello:
                        if (CoopNet.Instance.Mode == CoopMode.Host) SendManifest();
                        return;
                    case Msg.ItemManifest:
                        if (CoopNet.Instance.Mode == CoopMode.Client) ReceiveManifest(r);
                        return;
                    case Msg.ItemGone:
                        if (ready) ApplyGone(r.ReadInt32());
                        return;
                    case Msg.ItemAdd:
                        if (CoopNet.Instance.Mode == CoopMode.Client && ready) ReceiveNewItems(r);
                        return;
                    case Msg.ItemStateAsk:
                        if (CoopNet.Instance.Mode == CoopMode.Host && ready) SendStates(r);
                        return;
                    case Msg.ItemHold:
                    case Msg.ItemPlace:
                    case Msg.ItemPose:
                    case Msg.ItemFree:
                    case Msg.ItemStore:
                        break;
                    default:
                        return;
                }
                if (!ready) return;
                int id = r.ReadInt32();
                var op = GetItem(id);
                if (op == null)
                {
                    if (warnedMissing.Add(id)) Plugin.Log.LogWarning("Itens: " + type + " para id " + id + " sem item aqui (só aviso uma vez).");
                    return;
                }
                if (InMyHand(op))
                {
                    // Está na minha mão: o meu vale. Menos quando os dois pegaram quase juntos: aí fica com o host.
                    // (A carteira cada um tem a sua.)
                    if (type == Msg.ItemHold && r.ReadBoolean() && CoopNet.Instance.Mode == CoopMode.Client
                        && !yielding.ContainsKey(op) && op.GetComponent<WalletC>() == null) yielding[op] = Time.realtimeSinceStartup;
                    return;
                }

                switch (type)
                {
                    case Msg.ItemHold: RemoteHold(op); break;
                    case Msg.ItemPose: RemotePose(op, r); break;
                    case Msg.ItemPlace:
                    {
                        int dropId = r.ReadInt32();
                        HoldingLogicC hl;
                        if (drops.TryGetValue(dropId, out hl) && hl != null) RemotePlace(op, hl);
                        else Plugin.Log.LogWarning("Itens: encaixe " + dropId + " sem par para " + op.name);
                        break;
                    }
                    case Msg.ItemFree: RemoteFree(op, r); break;
                    case Msg.ItemStore: RemoteStore(op, r); break;
                }
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("ItemSync " + type + ": " + e);
            }
        }

        // ================= os dois com o mesmo item / o outro saiu com ele =================

        private static DragRigidbodyC Hands
        {
            get { var cam = GameRefs.Cam; return cam != null ? cam.GetComponent<DragRigidbodyC>() : null; }
        }

        private static bool InSlots(DragRigidbodyC drag, GameObject go)
        {
            return drag != null && (drag.isHolding1 == go || drag.isHolding2 == go || drag.isHolding3 == go);
        }

        private bool InMyHand(ObjectPickupC op) { return heldLocal.Contains(op) || InSlots(Hands, op.gameObject); }

        private void GiveUpItems()
        {
            if (yielding.Count == 0) return;
            var drag = Hands;
            if (drag == null) return;
            foreach (var op in new List<ObjectPickupC>(yielding.Keys))
            {
                // espera o item chegar na mão (0,2 s): tirar no meio da animação o jogo o poria na mão de novo
                if (op != null && (op.isTweenTransition || drag.tweenTransition) && Time.realtimeSinceStartup - yielding[op] < 1f) continue;
                yielding.Remove(op);
                if (op != null) GiveUp(op, drag);
            }
        }

        /// <summary>Tio: o host pegou este item quase ao mesmo tempo. Sai da minha mão e passa a seguir a do host.</summary>
        private void GiveUp(ObjectPickupC op, DragRigidbodyC drag)
        {
            var go = op.gameObject;
            if (InSlots(drag, go))
            {
                // apaga os lugares acesos (encaixes, pontos do macaco, adesivos), como ao largar no jogo
                try { op.NoLongerHolding(); }
                catch (Exception e) { Plugin.Log.LogWarning("Itens: soltar " + op.name + ": " + e.Message); }
                foreach (var c in op.GetComponents<MonoBehaviour>())
                {
                    if (c == null || c == op) continue;
                    var m = c.GetType().GetMethod("ThrowLogic", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                        | System.Reflection.BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                    if (m == null) continue;
                    try { m.Invoke(c, null); }
                    catch (Exception e) { Plugin.Log.LogWarning("Itens: soltar " + op.name + ": " + e.Message); }
                }
                // na mão o jogo desliga a colisão: liga para o RemoteHold guardar e devolver quando o host largar
                foreach (var c in op.GetComponents<Collider>()) { c.enabled = true; c.isTrigger = false; }
                if (drag.isHolding1 == go) { drag.isHolding1 = null; if (drag.isHolding2 != null) drag.Holding2ToHands(); }
                else if (drag.isHolding2 == go) { drag.isHolding2 = null; if (drag.isHolding3 != null) drag.Holding3To2(); }
                else drag.isHolding3 = null;
            }
            heldLocal.Remove(op);
            var store = !op.isPurchased && op.store != null ? op.store.GetComponent<StoreC>() : null;
            if (store != null && store.unPaidCatalogue.Remove(go)) HarmonyLib.Traverse.Create(op).Field("isInUnpaidCatalogue").SetValue(false);
            RemoteHold(op);
            int id;
            if (IdOf(op, out id)) CoopNet.Instance.SendReliable(Msg.ItemStateAsk, w => { w.Write(1); w.Write(id); });
            Plugin.Log.LogInfo("Itens: o host pegou " + op.name + " junto comigo; ficou com ele.");
        }

        /// <summary>
        /// O item estava na mão do outro jogador e ele não vai mais largá-lo (saiu da sala, ou soltou porque os dois pegaram
        /// juntos): volta para o lugar dele (macaco, balde, bomba, ignição, porta-luvas, prateleira) ou vai para o chão.
        /// </summary>
        private void LeaveHere(ObjectPickupC op)
        {
            RemoteItem ri;
            if (!remote.TryGetValue(op, out ri)) return;
            var go = op.gameObject;
            if (op.GetComponent<TyreIronC>() != null)
            {
                TyreSync.IronToJack(op);
                if (!remote.ContainsKey(op)) return;
            }
            remote.Remove(op);
            RestoreColliders(ri);
            if (go.GetComponent<iTween>() != null) return; // o jogo já está levando (passaporte indo para o guarda, peça encaixando)

            bool solid = false;
            foreach (var c in op.GetComponents<Collider>()) solid |= c.enabled;
            if (!solid) foreach (var c in op.GetComponents<Collider>()) c.enabled = true;
            SetLayer(go, LayerMask.NameToLayer("Default"));
            var rb = op.GetComponent<Rigidbody>();
            if (rb != null) { rb.isKinematic = true; rb.detectCollisions = true; }

            var pass = op.GetComponent<PassportLogicC>();
            if (pass != null && pass.holdingPosition != null)
            {
                Attach(op, pass.holdingPosition);
                go.layer = 8; // como o BorderLogicC ao devolver o passaporte
                Plugin.Log.LogInfo("Itens: " + op.name + " voltou para o lugar dele.");
                return;
            }
            var sponge = op.GetComponent<SpongeC>();
            if (sponge != null && sponge.bucket != null && sponge.water != null)
            {
                sponge.ReturnToBucket();
                Plugin.Log.LogInfo("Itens: " + op.name + " voltou para o balde.");
                return;
            }
            var home = HomeHolder(op);
            if (home != null && !home.isOccupied)
            {
                RemotePlace(op, home);
                return;
            }
            if (op.returnObject != null)
            {
                Attach(op, op.returnObject.transform);
                Plugin.Log.LogInfo("Itens: " + op.name + " voltou para o lugar dele.");
                return;
            }
            if (!op.isPurchased && op.returnPosition != null)
            {
                Attach(op, op.returnPosition);
                Plugin.Log.LogInfo("Itens: " + op.name + " (não pago) voltou para a prateleira.");
                var store = op.store != null ? op.store.GetComponent<StoreC>() : null;
                try { if (store != null) store.GateCheck(); } // o portão tinha fechado por causa dele
                catch (Exception e) { Plugin.Log.LogWarning("Itens: portão da loja: " + e.Message); }
                return;
            }
            PutOnGround(op);
        }

        private static void Attach(ObjectPickupC op, Transform place)
        {
            op.transform.parent = place;
            op.transform.localPosition = Vector3.zero;
            op.transform.localRotation = Quaternion.identity;
        }

        /// <summary>Encaixe de onde o item sempre sai: a pistola na bomba do posto e a chave do carro na ignição.</summary>
        private static HoldingLogicC HomeHolder(ObjectPickupC op)
        {
            var pump = op.GetComponent<RefuelLogicC>();
            if (pump != null) return pump.holderObj != null ? pump.holderObj.GetComponent<HoldingLogicC>() : null;
            if (op.name != "CarKey" || op.dropOffPoints == null) return null;
            foreach (var d in op.dropOffPoints)
            {
                var hl = d != null ? d.GetComponent<HoldingLogicC>() : null;
                if (hl != null && (hl.isCarKey || hl.targetObjectStringName == "CarKey")) return hl;
            }
            return null;
        }

        /// <summary>No chão (ou no banco/porta-malas) logo abaixo de onde estava, parado: se alguém pegar, o jogo liga a física.</summary>
        private static void PutOnGround(ObjectPickupC op)
        {
            var t = op.transform;
            t.parent = null;
            t.eulerAngles = op.throwRotAdjustment;
            var hits = Physics.RaycastAll(t.position + Vector3.up * 0.3f, Vector3.down, 40f, ~0, QueryTriggerInteraction.Ignore);
            Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
            var player = GameRefs.Player;
            var car = Car;
            foreach (var hit in hits)
            {
                var h = hit.transform;
                // player.transform, não a raiz: sentado, a raiz do jogador é o carro
                if (h.IsChildOf(t) || (player != null && h.IsChildOf(player.transform)) || hit.collider is CharacterController) continue;
                if (h.GetComponentInParent<UncleLogicC>() != null || h.GetComponentInParent<ObjectPickupC>() != null) continue;
                t.position = hit.point + Vector3.up * (BelowPivot(op) + 0.01f);
                bool inCar = car != null && h.IsChildOf(car.root);
                if (inCar) t.parent = car; // anda junto
                Plugin.Log.LogInfo("Itens: " + op.name + " ficou " + (inCar ? "no carro" : "no chão") + " (o outro jogador não vai mais largar).");
                return;
            }
            Plugin.Log.LogWarning("Itens: " + op.name + " sem chão embaixo; ficou onde estava.");
        }

        /// <summary>Quanto o item desce abaixo do ponto central dele.</summary>
        private static float BelowPivot(ObjectPickupC op)
        {
            float low = float.MaxValue;
            foreach (var r in op.GetComponentsInChildren<MeshRenderer>())
                if (r.enabled) low = Mathf.Min(low, r.bounds.min.y);
            return low == float.MaxValue ? 0f : Mathf.Clamp(op.transform.position.y - low, 0f, 1.5f);
        }

        // ================= o outro jogador =================

        private RemoteItem GetRemote(ObjectPickupC op)
        {
            RemoteItem ri;
            if (!remote.TryGetValue(op, out ri)) { ri = new RemoteItem(); remote[op] = ri; }
            return ri;
        }

        private void RemoteHold(ObjectPickupC op)
        {
            released.Remove(op);
            var ri = GetRemote(op);
            if (TyreSync.Instance != null) TyreSync.Instance.OnRemotePickUp(op);
            ReleaseFromPlacement(op);
            op.transform.parent = null;
            // Como o jogo faz ao pegar (ObjectPickupC.MoveToSlot1): sem física na mão.
            var rb = op.GetComponent<Rigidbody>();
            if (rb != null)
            {
                if (op.connectedTo == null) DestroyImmediate(rb);
                else { rb.isKinematic = true; rb.detectCollisions = false; }
            }
            if (ri.disabled.Count == 0)
            {
                foreach (var c in op.GetComponentsInChildren<Collider>(true))
                {
                    if (c.enabled) { c.enabled = false; ri.disabled.Add(c); }
                }
            }
            SetLayer(op.gameObject, LayerMask.NameToLayer("Default"));
            Plugin.Log.LogInfo("Itens: o outro jogador pegou " + op.name);
        }

        private void RemotePose(ObjectPickupC op, BinaryReader r)
        {
            var ri = GetRemote(op);
            if (ri.disabled.Count == 0 && !ri.hasPose) RemoteHold(op); // perdeu o "peguei"
            ReadPose(r, out ri.carSpace, out ri.pos, out ri.rot);
            if (!ri.hasPose) { ri.hasPose = true; ApplyPose(op.transform, ri, 1f); }
        }

        private void RemotePlace(ObjectPickupC op, HoldingLogicC hl)
        {
            RemoteItem ri;
            // Colisão só volta depois da animação de encaixe: uma peça sólida entrando no motor empurrava o carro.
            if (remote.TryGetValue(op, out ri)) { remote.Remove(op); StartCoroutine(RestoreCollidersLater(ri, 0.6f)); }
            if (op.placedAt != null || op.inventoryPlacedAt != null) ReleaseFromPlacement(op);
            var rb = op.GetComponent<Rigidbody>();
            if (rb != null && op.connectedTo == null) DestroyImmediate(rb);
            if (hl.isOccupied && hl.targetObject != null && hl.targetObject != op.gameObject)
            {
                Plugin.Log.LogWarning("Itens: encaixe " + hl.name + " já ocupado por " + hl.targetObject.name);
            }
            // Igual ao DragRigidbodyC.DropOffCheck do jogo.
            op.targetDropOff = hl.gameObject;
            hl.targetObject = op.gameObject;
            SetLayer(op.gameObject, LayerMask.NameToLayer("Default"));
            op.SendMessage("DropOff", SendMessageOptions.DontRequireReceiver);
            Plugin.Log.LogInfo("Itens: o outro jogador encaixou " + op.name + " em " + hl.name);
        }

        private void RemoteFree(ObjectPickupC op, BinaryReader r)
        {
            bool carSpace; Vector3 pos; Quaternion rot;
            ReadPose(r, out carSpace, out pos, out rot);
            bool inCar = r.ReadBoolean();
            int layer = r.ReadInt32();
            Plugin.Log.LogInfo("Itens: o outro jogador soltou " + op.name);

            RemoteItem ri;
            if (remote.TryGetValue(op, out ri)) { RestoreColliders(ri); remote.Remove(op); }
            var tmp = new RemoteItem { carSpace = carSpace, pos = pos, rot = rot };
            op.transform.parent = null;
            ApplyPose(op.transform, tmp, 1f);
            SetLayer(op.gameObject, layer);
            // Parado onde o outro deixou, sem física aqui (antes caía pelo chão). Se pegar, o jogo liga a física.
            var rb = op.GetComponent<Rigidbody>();
            if (rb != null) { rb.velocity = Vector3.zero; rb.angularVelocity = Vector3.zero; rb.isKinematic = true; }
            var car = Car;
            if (inCar && car != null) op.transform.parent = car; // dentro do carro: anda junto
        }

        private void RemoteStore(ObjectPickupC op, BinaryReader r)
        {
            var pos = NetIO.GetVector3(r);
            var rot = NetIO.GetQuaternion(r);
            byte where = r.ReadByte();
            string slotPath = r.ReadString();
            var lp = NetIO.GetVector3(r);
            var lr = NetIO.GetQuaternion(r);
            RemoteItem ri;
            if (remote.TryGetValue(op, out ri)) { RestoreColliders(ri); remote.Remove(op); }
            var slot = ResolveSlot(where, slotPath);
            if (slot != null && PlaceInSlot(op, slot, lp, lr))
            {
                // ele já está carregando a cesta: o que entrou nela fica sem colisão junto com ela
                RemoteItem box;
                if (where == StoreItem && remote.TryGetValue(ContainerOf(slot), out box))
                    foreach (var c in op.GetComponentsInChildren<Collider>(true))
                        if (c.enabled) { c.enabled = false; box.disabled.Add(c); }
                Plugin.Log.LogInfo("Itens: o outro jogador guardou " + op.name + " em " + slot.name + (where == StoreHome ? " (depósito de casa)" : where == StoreItem ? " (" + ContainerOf(slot).name + ")" : " (porta-malas)"));
                return;
            }
            if (where != StoreNone) Plugin.Log.LogWarning("Itens: espaço " + slotPath + " não achado aqui; " + op.name + " fica só no lugar.");
            var car = Car;
            if (car == null) return;
            op.transform.parent = car;
            op.transform.localPosition = pos;
            op.transform.localRotation = rot;
            var rb = op.GetComponent<Rigidbody>();
            if (rb != null) rb.isKinematic = true;
            if (where == StoreItem) { op.transform.parent = null; return; } // cesta não achada: no lugar, sem andar com o carro
            Plugin.Log.LogInfo("Itens: o outro jogador guardou " + op.name + " no porta-malas");
        }

        private void UpdateRemote()
        {
            float k = 1f - Mathf.Exp(-15f * Time.deltaTime);
            List<ObjectPickupC> dead = null;
            foreach (var kv in remote)
            {
                if (kv.Key == null) { (dead ?? (dead = new List<ObjectPickupC>())).Add(kv.Key); continue; }
                if (kv.Value.hasPose) ApplyPose(kv.Key.transform, kv.Value, k);
            }
            if (dead != null) foreach (var d in dead) remote.Remove(d);
        }

        private static void ApplyPose(Transform t, RemoteItem ri, float k)
        {
            Vector3 pos = ri.pos;
            Quaternion rot = ri.rot;
            if (ri.carSpace)
            {
                var car = Car;
                if (car == null) return;
                pos = car.TransformPoint(pos);
                rot = car.rotation * rot;
            }
            if (k >= 1f || (t.position - pos).sqrMagnitude > 9f) { t.position = pos; t.rotation = rot; return; }
            t.position = Vector3.Lerp(t.position, pos, k);
            t.rotation = Quaternion.Slerp(t.rotation, rot, k);
        }

        private static void ReadPose(BinaryReader r, out bool carSpace, out Vector3 pos, out Quaternion rot)
        {
            carSpace = r.ReadBoolean();
            pos = NetIO.GetVector3(r);
            rot = NetIO.GetQuaternion(r);
        }

        private static System.Collections.IEnumerator RestoreCollidersLater(RemoteItem ri, float delay)
        {
            yield return new WaitForSeconds(delay);
            RestoreColliders(ri);
        }

        private static void RestoreColliders(RemoteItem ri)
        {
            foreach (var c in ri.disabled) if (c != null) c.enabled = true;
            ri.disabled.Clear();
        }

        private static void SetLayer(GameObject go, int layer)
        {
            if (layer < 0) return;
            foreach (var t in go.GetComponentsInChildren<Transform>(true)) t.gameObject.layer = layer;
        }

        /// <summary>
        /// Tira o item do encaixe/porta-malas como o ObjectPickupC.PickUp do jogo faz, mas sem pôr na mão do
        /// jogador local (o item está na mão do outro).
        /// </summary>
        private static void ReleaseFromPlacement(ObjectPickupC op)
        {
            iTween.Stop(op.gameObject);
            if (op.placedAt != null)
            {
                var hl = op.placedAt.GetComponent<HoldingLogicC>();
                if (op.isInEngine)
                {
                    op.isInEngine = false;
                    var ec = op.GetComponent<EngineComponentC>();
                    if (ec != null)
                    {
                        try
                        {
                            if (ec.acceleration > 0f && ec.carLogic != null) ec.carLogic.SendMessage("EngineDamageNone", SendMessageOptions.DontRequireReceiver);
                            ec.RemoveStatsFromCarPerf();
                            if (ec.bolt != null && ec.carLogic != null)
                            {
                                // pneu: como o fim do ObjectPickupC.RemoveFromEngine do jogo
                                var logic = ec.carLogic.GetComponent<CarLogicC>();
                                int n = ec.wheelInstallID - 1;
                                if (logic != null && n >= 0 && n < logic.wheelObjects.Length)
                                {
                                    var ws = logic.wheelObjects[n].GetComponent<WheelScriptPCC>();
                                    if (ws != null) ws.wheelTransform = null;
                                }
                                var perf = ec.carLogic.GetComponent<CarPerformanceC>();
                                if (perf != null) perf.RemoveTyreRefs();
                            }
                        }
                        catch (Exception e) { Plugin.Log.LogWarning("Itens: tirar peça do motor: " + e.Message); }
                    }
                }
                if (op.isInGateLock) LeaveYardGate(op, hl);
                if (hl != null)
                {
                    hl.isOccupied = false;
                    try { hl.StopFunctionalLogic(); } catch { }
                    if (hl.targetObject == op.gameObject) hl.targetObject = null;
                }
                op.placedAt = null;
            }

            var p = op.transform.parent;
            if (p != null && p.parent != null)
            {
                var mirror = p.parent.GetComponent<MirrorLogicC>();
                if (mirror != null) mirror.keyHolder = null;
            }

            InventoryLogicC wheelInv;
            int wheelNo = WheelHolder(op.transform.parent, out wheelInv);
            if (wheelNo > 0)
            {
                if (!HasOtherItem(op.transform.parent, op)) SetWheelFree(wheelInv, wheelNo, true);
                // o jogo marca, ao carregar o save, o 1º lugar para todas as rodas: solta também o marcado, se está vazio
                InventoryLogicC markedInv;
                int marked = WheelHolder(op.inventoryPlacedAt, out markedInv);
                if (marked > 0 && op.inventoryPlacedAt != op.transform.parent && !HasOtherItem(op.inventoryPlacedAt, op)) SetWheelFree(markedInv, marked, true);
                if (!wheelInv.isHomeInventory && !wheelInv.isCrateInventory)
                {
                    var cl = GameRefs.CarLogic;
                    var perf = cl != null ? cl.GetComponent<CarPerformanceC>() : null;
                    if (perf != null)
                    {
                        perf.carBootWeight -= op.rigidMass;
                        perf.totalCarWeight -= op.rigidMass;
                        try { perf.UpdateWeight(); } catch { }
                    }
                }
                op.inventoryPlacedAt = null;
            }
            else if (op.inventoryPlacedAt != null)
            {
                var relay = op.inventoryPlacedAt.GetComponent<InventoryRelayC>();
                if (relay != null)
                {
                    relay.isOccupied = false;
                    if (op.dimensionY == 2 && op.dimensionX == 1 && op.dimensionZ == 1 && relay.spaceAbove != null)
                    {
                        var above = relay.spaceAbove.GetComponent<InventoryRelayC>();
                        if (above != null) above.isOccupied = false;
                    }
                    if (Array.IndexOf(MultiSlots, relay.name) >= 0) { try { relay.UnOccupy(); } catch { } }
                    var inv = relay.inventoryBase != null ? relay.inventoryBase.GetComponent<InventoryLogicC>() : null;
                    if (inv != null)
                    {
                        try
                        {
                            if (!inv.isHomeInventory && !inv.isCrateInventory)
                            {
                                var cl = GameRefs.CarLogic;
                                var perf = cl != null ? cl.GetComponent<CarPerformanceC>() : null;
                                if (perf != null)
                                {
                                    perf.carBootWeight -= op.rigidMass;
                                    perf.totalCarWeight -= op.rigidMass;
                                    perf.UpdateWeight();
                                }
                            }
                            inv.AvailableSlotCount();
                            inv.UpdateInventory();
                        }
                        catch (Exception e) { Plugin.Log.LogWarning("Itens: tirar do porta-malas: " + e.Message); }
                    }
                }
                op.inventoryPlacedAt = null;
            }
        }

        /// <summary>
        /// Peça tirada do motor do portão do ferro-velho (ObjectPickupC.RemoveFromGateLock do jogo): o portão fica sem ela e o
        /// lugar volta a brilhar e a aceitar outra. Sem isto o portão daqui ainda abria com a peça que o outro levou.
        /// </summary>
        private static void LeaveYardGate(ObjectPickupC op, HoldingLogicC hl)
        {
            op.isInGateLock = false;
            var engine = hl != null ? hl.transform.parent : null;
            var yard = engine != null && engine.parent != null ? engine.parent.GetComponent<ScrapYardC>() : null;
            if (yard == null) return;
            var go = op.gameObject;
            if (yard.gateBattery == go) yard.gateBattery = null;
            if (yard.gateEngine == go) yard.gateEngine = null;
            if (yard.gateCarburettor == go) yard.gateCarburettor = null;
            if (yard.gateGasTank == go) yard.gateGasTank = null;
            // (as peças que já vêm no portão não têm targetObject) outra já está entrando no lugar: não acende
            if (hl.targetObject == null || hl.targetObject == go) hl.GhostGlowStart();
        }

        private static readonly string[] MultiSlots =
        {
            "2x2x1", "3x2x1", "2x1x2", "2x2x2", "2x2x3", "2x1x3", "3x2x3", "4x2x2", "4x2x3", "4x1x1", "4x2x1"
        };
    }

    /// <summary>Compra cancelada: o jogo tira da cesta o que não foi pago e devolve à prateleira (só no jogo de quem pegou).</summary>
    [HarmonyLib.HarmonyPatch(typeof(ObjectPickupC), "ShopOutOfInventory")]
    internal static class BasketReturnPatch
    {
        private static void Postfix(ObjectPickupC __instance)
        {
            var net = CoopNet.Instance;
            if (net == null || !net.Connected || ItemSync.Instance == null) return;
            try { ItemSync.Instance.MovedByGame(__instance); }
            catch (Exception e) { Plugin.Log.LogError("ItemSync: " + e); }
        }
    }
}
