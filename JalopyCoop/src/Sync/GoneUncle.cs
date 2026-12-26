using System;
using System.Collections.Generic;
using HarmonyLib;
using JalopyCoop.Net;
using UnityEngine;

namespace JalopyCoop.Sync
{
    /// <summary>
    /// Save em que a história do tio já acabou (uncleGoneForever): o jogo desliga o tio-NPC e manda os pedaços do modelo
    /// para longe (UncleGoneForeverLogic, 3,5 s depois de carregar). No co-op esse NPC é o corpo do jogador-tio na tela do
    /// host (e o molde das animações do host na tela do tio), então o host não via ninguém.
    ///  - Conectado: o corpo volta (sem fala e sem "cérebro": o UncleSync já cuida disso).
    ///  - Desconectou: o host volta a ficar sem o tio, como no save dele.
    /// O save não muda: o jogo só grava "uncleStoryCompleted" quando é verdadeiro, e aqui garantimos que ele continue.
    /// </summary>
    internal static class GoneUncle
    {
        private struct Piece { public Transform t; public Vector3 pos; public Quaternion rot; }

        private static UncleLogicC hidden;                 // o jogo já escondeu este tio
        private static readonly List<Piece> pieces = new List<Piece>(); // onde os pedaços ficavam
        private static UncleLogicC broughtBack;            // este tio só está aqui por causa do co-op

        /// <summary>Antes de o jogo espalhar os pedaços: guarda onde estavam (sempre: o tio pode conectar depois).</summary>
        internal static void Remember(UncleLogicC logic)
        {
            if (hidden == logic) return; // chamado de novo: já estão longe
            hidden = logic;
            pieces.Clear();
            for (int i = 0; i < logic.transform.childCount; i++)
            {
                var c = logic.transform.GetChild(i);
                pieces.Add(new Piece { t = c, pos = c.localPosition, rot = c.localRotation });
            }
        }

        /// <summary>Conectado (os dois lados), todo quadro: só faz algo quando o jogo diz que o tio foi embora.</summary>
        internal static void BringBack(UncleLogicC logic)
        {
            if (!logic.uncleGoneForever) return;
            logic.uncleGoneForever = false; // também impede o jogo de escondê-lo, se ainda está carregando
            broughtBack = logic;
            if (hidden == logic)
            {
                foreach (var p in pieces)
                {
                    if (p.t == null || p.t.parent != logic.transform) continue;
                    p.t.localPosition = p.pos;
                    p.t.localRotation = p.rot;
                }
                var anim = logic.GetComponent<Animator>();
                if (anim != null) anim.enabled = true;
            }
            Plugin.Log.LogInfo("Tio-NPC: a história dele já acabou neste save, mas no co-op ele volta (é o corpo do jogador-tio).");
        }

        /// <summary>A conexão acabou: o host volta a ficar sem o tio.</summary>
        internal static void SendAway()
        {
            var logic = broughtBack;
            broughtBack = null;
            if (logic == null) return; // nada a fazer, ou a cena já trocou
            logic.uncleGoneForever = true;
            logic.isSat = false;
            logic.transform.parent = null;
            logic.transform.position = new Vector3(0f, -1000f, -1000f); // como o Scene1_LogicC
            if (hidden != logic)
            {
                logic.UncleGoneForeverLogic(); // o jogo ainda não tinha escondido: faz agora, do jeito dele
            }
            else
            {
                var anim = logic.GetComponent<Animator>();
                if (anim != null) anim.enabled = false;
                for (int i = 0; i < logic.transform.childCount; i++) logic.transform.GetChild(i).position = new Vector3(-2000f, -2000f, 0f);
            }
            var cc = logic.GetComponent<CharacterController>();
            if (cc != null) cc.enabled = false;
            Plugin.Log.LogInfo("Tio-NPC: o jogador-tio saiu; o tio volta a não existir neste save.");
        }

        /// <summary>Host salvando o dia: o fim da história continua no save, mesmo com o tio "de volta" no co-op.</summary>
        internal static void KeepStoryInSave()
        {
            if (broughtBack != null) ES3.Save(true, "uncleStoryCompleted");
        }
    }

    [HarmonyPatch(typeof(UncleLogicC), "UncleGoneForeverLogic")]
    internal static class GoneUnclePatch
    {
        private static void Prefix(UncleLogicC __instance)
        {
            try { GoneUncle.Remember(__instance); }
            catch (Exception e) { Plugin.Log.LogError("GoneUncle: " + e); }
        }
    }

    [HarmonyPatch(typeof(MainMenuC), "SaveData")]
    internal static class GoneUncleSavePatch
    {
        private static void Prefix(int state)
        {
            var net = CoopNet.Instance;
            if (state != 0 || net == null || net.Mode != CoopMode.Host) return;
            try { GoneUncle.KeepStoryInSave(); }
            catch (Exception e) { Plugin.Log.LogError("GoneUncle: " + e); }
        }
    }
}
