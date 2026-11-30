using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using JalopyCoop.Net;
using JalopyCoop.Sync;
using UnityEngine;

namespace JalopyCoop.Diagnostics
{
    /// <summary>
    /// Roteiro "estrada": o tio entra com o host já viajando. O host, sozinho, mexe nas coisas, escolhe a rota, leva o
    /// carro para a estrada, paga o motel e gasta um item; escreve host-pronto.txt e só então quem roda o teste abre o
    /// tio. Depois os dois escrevem o mesmo estado (linhas ESTADO), para comparar.
    /// </summary>
    public partial class AutoTest
    {
        private bool joinPrepStarted, joinPrepDone;
        private float joinInGame = -1f;

        /// <summary>Chamado todo quadro, só no host e só neste roteiro.</summary>
        private void JoinPrepUpdate()
        {
            if (joinPrepStarted) return;
            if (!GameRefs.InGame || GameRefs.CarLogic == null) { joinInGame = -1f; return; }
            if (joinInGame < 0f) joinInGame = Time.realtimeSinceStartup;
            if (Time.realtimeSinceStartup - joinInGame < 20f) return;
            joinPrepStarted = true;
            StartCoroutine(JoinPrep());
        }

        private string JoinDir()
        {
            var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(BepInEx.Paths.ExecutablePath), Path.Combine("..", "autotest")));
            var d = Path.Combine(root, Scenario);
            Directory.CreateDirectory(d);
            return d;
        }

        private void Try(Action a, string what)
        {
            try { a(); } catch (Exception e) { Line("FALHOU  " + what + ": " + e.Message); Plugin.Log.LogError("[TESTE] " + what + ": " + e); fail++; }
        }

        private IEnumerator JoinPrep()
        {
            side = "host";
            Line("preparo sozinho (tio ainda fechado)");
            var cl = GameRefs.CarLogic;
            var car = GameRefs.Car;
            Try(() => { var s = cl.playerSeat.GetComponent<SeatLogicC>(); if (!s.isSat) s.Trigger(); }, "sentar");
            yield return new WaitForSeconds(3f);
            Try(() =>
            {
                foreach (var m in car.root.GetComponentsInChildren<MirrorLogicC>(true))
                {
                    if (m.currentPos != 0 || m.keyHolder != null) continue; // a chave atrás dele iria para a mão
                    try { m.Trigger(); } catch (NullReferenceException) { }
                }
            }, "quebra-sol");
            foreach (var h in car.root.GetComponentsInChildren<HeadlightLogicC>(true)) { var hh = h; Try(() => hh.StartCoroutine("Trigger"), "farol"); }
            Try(() => { var d = FindObjectsOfType<PushDrawC>().FirstOrDefault(); if (d != null) d.Trigger(); Line("gaveta: " + (d != null ? d.name : "nenhuma aqui")); }, "gaveta");

            TrafficForceConfig();
            var rg = RouteGeneratorC.Global;
            var segs = new[] { rg.route1Segments, rg.route2Segments, rg.route3Segments };
            var dist = new[] { rg.route1Distance, rg.route2Distance, rg.route3Distance };
            int route = 1, best = -1; string names;
            for (int r = 0; r < 3; r++) { int n = TrafficNodes(segs[r], dist[r], out names); if (n > best) { best = n; route = r + 1; } }
            var relay = Resources.FindObjectsOfTypeAll<MapRelayC>().FirstOrDefault(m => m.gameObject.scene.IsValid() && m.routeNumber == route);
            if (relay == null) { Line("FALHOU  sem mapa"); yield break; }
            Try(() => { RouteSync.LockLikeClick(relay); relay.SpawnRoute(); }, "rota");
            Line("host escolheu a rota " + route + " sozinho (" + best + " lugares para trânsito)");
            yield return new WaitForSeconds(20f);

            Try(() =>
            {
                var m = FindObjectsOfType<MotelLogicC>().FirstOrDefault(x => !x.hasPaid);
                if (m != null) m.Payed();
                Line("motel pago: " + (m != null ? "quarto " + m.roomNumber : "nenhum"));
            }, "motel");
            Try(() =>
            {
                var it = FindObjectsOfType<ObjectPickupC>().Where(o => o.inventoryPlacedAt == null && o.placedAt == null && !o.isPurchased && !o.transform.IsChildOf(car))
                    .OrderBy(o => o.name, StringComparer.Ordinal).FirstOrDefault();
                if (it != null) Destroy(it.gameObject);
                Line("gastei: " + (it != null ? it.name : "nada"));
            }, "gastar item");
            Try(() =>
            {
                var body = GameRefs.CarBody;
                var seg = rg.spawnedRouteSegments.Where(s => s != null && s.GetComponent<SpawnContinueC>() != null).ToList();
                var t = seg[seg.Count / 2];
                body.isKinematic = true; // parado onde foi posto
                var from = t.transform.position + Vector3.up * 130f;
                RaycastHit hit;
                car.position = Physics.Raycast(from, Vector3.down, out hit, 400f, ~0, QueryTriggerInteraction.Ignore) ? hit.point + Vector3.up : t.transform.position + Vector3.up * 2f;
                Line("carro na estrada, trecho " + t.name + " " + car.position);
            }, "estrada");
            yield return new WaitForSeconds(4f);
            joinPrepDone = true;
            File.WriteAllText(Path.Combine(JoinDir(), "host-pronto.txt"), "ok");
            Line("host pronto: pode abrir o tio");
        }

        private void State(string when)
        {
            Try(() =>
            {
                Action<string, object> S = (k, v) => Line("ESTADO " + when + " | " + k + " = " + v);
                var rg = RouteGeneratorC.Global;
                S("país/rota/criada/estrada", rg.routeLevel + "/" + rg.routeChosen + "/" + rg.routeGenerated + "/" + rg.currentRoadCondition);
                S("chuva", rg.rainType);
                S("trechos", string.Join(";", rg.spawnedRouteSegments.Where(s => s != null && s.GetComponent<SpawnContinueC>() != null).Select(s => s.name + "@" + Mathf.RoundToInt(s.transform.position.z)).ToArray()));
                S("cidades", string.Join(";", FindObjectsOfType<Hub_CitySpawnC>().Select(h => h.name + "@" + Mathf.RoundToInt(h.transform.position.z)).OrderBy(x => x, StringComparer.Ordinal).ToArray()));
                S("motéis", string.Join(";", FindObjectsOfType<MotelLogicC>().OrderBy(m => m.transform.position.z).Select(m =>
                {
                    var k = Traverse.Create(m).Field("spawnedRoomKey").GetValue<GameObject>();
                    return m.roomNumber + " pago=" + m.hasPaid + " chave=" + (k != null);
                }).ToArray()));
                S("quebra-sóis", string.Join(",", GameRefs.Car.root.GetComponentsInChildren<MirrorLogicC>(true).Select(m => m.currentPos.ToString()).OrderBy(x => x).ToArray()));
                S("faróis", string.Join(",", GameRefs.Car.root.GetComponentsInChildren<HeadlightLogicC>(true).Select(m => m.currentPos.ToString()).ToArray()));
                S("gavetas abertas", FindObjectsOfType<PushDrawC>().Count(d => d.currentPos == 1));
                S("portas abertas/trancadas", FindObjectsOfType<EnvironmentDoorsC>().Count(d => d.open) + "/" + FindObjectsOfType<EnvironmentDoorsC>().Count(d => d.isLocked));
                S("itens", string.Join(",", FindObjectsOfType<ObjectPickupC>().GroupBy(o => o.name).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key + " x" + g.Count()).ToArray()));
                S("pagos", FindObjectsOfType<ObjectPickupC>().Count(o => o.isPurchased));
                var w = Purse;
                S("dinheiro", w.TotalWealth + w.incomingFunds);
                int a, b, c, d2; float gap;
                Line("trânsito (" + when + "): " + TrafficSync.Instance.DebugSummary(out a, out b, out c, out d2, out gap));
                Line("jogador (" + when + "): a " + (GameRefs.Player.transform.position - GameRefs.Car.position).magnitude.ToString("0.0") + " m do carro, sentado pelo mod " + UncleSync.Instance.IsSeated);
            }, "estado");
        }

        private static WalletC Purse { get { return GameObject.FindWithTag("Director").GetComponent<DirectorC>().wallet.GetComponent<WalletC>(); } }

        private IEnumerator JoinScript(bool host)
        {
            float t0 = Time.time;
            yield return Until(t0, 15f);
            State("1-entrou");
            yield return Shot("1_entrou");
            float before = Purse.TotalWealth + Purse.incomingFunds;
            // os dois gastando ao mesmo tempo, sem casar com o total do host (a cada 5 s): 40 x 3 (host) e 40 x 2 (tio)
            for (int i = 0; i < 40; i++)
            {
                yield return Until(t0, 20f + i * (host ? 0.61f : 0.53f));
                Purse.TotalWealth -= host ? 3f : 2f;
            }
            yield return Until(t0, 58f);
            State("2-dinheiro");
            float now = Purse.TotalWealth + Purse.incomingFunds;
            Check("dinheiro: nenhum gasto se perdeu", Mathf.Abs(before - now - 200f) < 0.5f, before + " - 200 = " + now);
            Check("menu do jogo vivo (MainMenuC.Global)", MainMenuC.Global != null, "");
            Check("sem exceções durante o roteiro", errors == 0, errors + " erros");
            if (host) TrafficRestoreConfig();
            yield return Finish(t0, 64f);
        }
    }
}
