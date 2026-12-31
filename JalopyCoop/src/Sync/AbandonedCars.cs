using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using JalopyCoop.Net;
using UnityEngine;

namespace JalopyCoop.Sync
{
    /// <summary>
    /// Carros abandonados na estrada: porta-malas (DoorLogicC) e capô (a trava, BonnetHandleLogicC, e a tampa, BonnetLogicC).
    /// Vai pelo clique, com o lugar do carro (a tampa aberta sai do lugar): InteractSync tipos Boot e Hood. A luz de dentro vai
    /// como interruptor (InteractSync.LocalLight). O limpador e o esguicho deles são só enfeite: no jogo o clique dá erro (procuram
    /// peças que só o nosso carro tem) e nada acontece.
    /// </summary>
    internal static class AbandonedCars
    {
        private static readonly FieldInfo HoodOpenField = AccessTools.Field(typeof(BonnetLogicC), "open");
        private static readonly Dictionary<Component, float> closing = new Dictionary<Component, float>(); // fechando aqui a pedido do outro

        internal static AbandonCarC Of(Component c) { return c.GetComponentInParent<AbandonCarC>(); }

        // ---------- clique aqui ----------

        private static void Send(AbandonCarC car, byte kind, int state, string what)
        {
            if (!InteractSync.CanSend) return;
            InteractSync.Send(car.transform.position, kind, state);
            Plugin.Log.LogInfo("Carro abandonado: eu " + what);
        }

        internal static void LocalBoot(DoorLogicC d)
        {
            var car = Of(d);
            if (car == null || d.isLocked) return;
            Send(car, InteractSync.KindBoot, d.open ? 0 : 1, d.open ? "fechei o porta-malas" : "abri o porta-malas");
        }

        internal static void LocalLatch(BonnetHandleLogicC h)
        {
            var car = Of(h);
            var hood = car != null && h.bonnetTarget != null ? h.bonnetTarget.GetComponent<BonnetLogicC>() : null;
            if (hood == null || hood.abandonBonnetPopped) return; // já solto: só a alavanquinha mexe
            Send(car, InteractSync.KindHood, 1, "puxei a trava do capô");
        }

        internal static void LocalHood(BonnetLogicC b)
        {
            var car = Of(b);
            if (car == null) return;
            bool open = HoodOpen(b);
            if (!open && !b.abandonBonnetPopped) return; // trancado: só balança
            Send(car, InteractSync.KindHood, open ? 0 : 2, open ? "fechei o capô" : "abri o capô");
        }

        // ---------- o outro clicou ----------

        internal static void Apply(AbandonCarC car, byte kind, int state)
        {
            if (kind == InteractSync.KindBoot)
            {
                var d = car.GetComponentInChildren<DoorLogicC>();
                if (d == null) { Plugin.Log.LogWarning("Carro abandonado: porta-malas não achado."); return; }
                ApplyBoot(d, state == 1);
                Plugin.Log.LogInfo("Carro abandonado: o outro jogador " + (state == 1 ? "abriu" : "fechou") + " o porta-malas");
                return;
            }
            var b = car.GetComponentInChildren<BonnetLogicC>();
            if (b == null) { Plugin.Log.LogWarning("Carro abandonado: capô não achado."); return; }
            ApplyHood(b, state);
            Plugin.Log.LogInfo("Carro abandonado: o outro jogador " + (state == 1 ? "puxou a trava do capô" : state == 2 ? "abriu o capô" : "fechou o capô"));
        }

        /// <summary>
        /// Mesmo Trigger do jogo. Com a rede lenta, fechar e abrir podem chegar juntos: o jogo só marca "fechado" no fim da
        /// animação, então quem está fechando conta como fechado, e a animação antiga para antes da nova.
        /// </summary>
        internal static void ApplyBoot(DoorLogicC d, bool open)
        {
            if ((d.open && !Closing(d)) == open) return;
            iTween.Stop(d.transform.parent.gameObject);
            d.open = !open;
            d.StartCoroutine("Trigger");
            Mark(d, !open);
        }

        /// <summary>0 fechado, 1 trava puxada, 2 aberto.</summary>
        internal static void ApplyHood(BonnetLogicC b, int state)
        {
            bool open = HoodOpen(b) && !Closing(b);
            if (state == 1)
            {
                if (open || b.abandonBonnetPopped) return;
                var car = Of(b);
                var latch = car != null ? car.GetComponentInChildren<BonnetHandleLogicC>() : null;
                if (latch != null) latch.Trigger(); else b.PopBonnet();
                return;
            }
            if (open == (state == 2)) return;
            iTween.Stop(b.transform.parent.gameObject);
            b.abandonBonnetPopped = true;
            HoodOpenField.SetValue(b, state != 2);
            b.StartCoroutine("Trigger");
            Mark(b, state != 2);
        }

        internal static int HoodState(BonnetLogicC b) { return HoodOpen(b) ? 2 : b.abandonBonnetPopped ? 1 : 0; }
        private static bool HoodOpen(BonnetLogicC b) { return (bool)HoodOpenField.GetValue(b); }

        private static bool Closing(Component c)
        {
            float until;
            return closing.TryGetValue(c, out until) && Time.time < until;
        }

        private static void Mark(Component c, bool isClosing)
        {
            if (isClosing) closing[c] = Time.time + 0.35f; // a animação de fechar leva 0,3 s
            else closing.Remove(c);
        }
    }

    [HarmonyPatch(typeof(DoorLogicC), "Trigger")]
    internal static class AbandonedBootPatch
    {
        private static void Prefix(DoorLogicC __instance)
        {
            try { AbandonedCars.LocalBoot(__instance); }
            catch (Exception e) { Plugin.Log.LogError("AbandonedCars: " + e); }
        }
    }

    [HarmonyPatch(typeof(BonnetHandleLogicC), "Trigger")]
    internal static class AbandonedLatchPatch
    {
        private static void Prefix(BonnetHandleLogicC __instance)
        {
            try { AbandonedCars.LocalLatch(__instance); }
            catch (Exception e) { Plugin.Log.LogError("AbandonedCars: " + e); }
        }
    }

    [HarmonyPatch(typeof(BonnetLogicC), "Trigger")]
    internal static class AbandonedHoodPatch
    {
        private static void Prefix(BonnetLogicC __instance)
        {
            try { AbandonedCars.LocalHood(__instance); }
            catch (Exception e) { Plugin.Log.LogError("AbandonedCars: " + e); }
        }
    }
}
