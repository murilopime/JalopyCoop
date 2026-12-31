using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace JalopyCoop.Patches
{
    /// <summary>
    /// Enquanto o jogador escreve (chat ou um campo do F7), o teclado é da escrita: sem isto, digitar "w" acelerava o carro.
    /// O jogo lê o teclado de dois jeitos: Input.GetKey... (direto) e pelos eixos da Unity ("Horizontal", "Jump", "Pause"), que
    /// são nativos e por isso são trocados nas funções que os usam. Mouse, controle e F1 a F15 continuam valendo.
    /// </summary>
    internal static class TypingBlock
    {
        private static bool typing;
        private static int from = int.MaxValue, until = -1; // quadros em que o jogo não recebe o teclado
        private static int beat = -100;                     // último aviso de quem escreve
        private static bool real;                           // o próprio mod está perguntando

        /// <summary>
        /// Todo quadro: alguém está escrevendo? Começa a valer no quadro seguinte e termina no fim deste (o Enter e o Esc que
        /// fecham a escrita também não chegam ao jogo).
        /// </summary>
        internal static void Set(bool on)
        {
            int f = Time.frameCount;
            beat = f;
            if (on == typing) return;
            typing = on;
            if (on) { from = f + 1; until = int.MaxValue; }
            else until = f;
        }

        internal static bool On
        {
            get
            {
                int f = Time.frameCount;
                return f >= from && f <= until && f - beat < 10; // sem notícia de quem escreve: nunca deixa o jogo sem teclado
            }
        }

        /// <summary>A tecla foi apertada agora, mesmo com o jogo sem teclado.</summary>
        internal static bool Pressed(KeyCode key)
        {
            real = true;
            try { return Input.GetKeyDown(key); }
            finally { real = false; }
        }

        internal static bool Held(KeyCode key)
        {
            real = true;
            try { return Input.GetKey(key); }
            finally { real = false; }
        }

        // ================= Input.GetKey, GetKeyDown, GetKeyUp =================

        private static bool Free(string name)
        {
            if (!On || real || string.IsNullOrEmpty(name)) return true;
            return name.StartsWith("mouse ", StringComparison.Ordinal) || name.StartsWith("joystick", StringComparison.Ordinal)
                || (name.Length > 1 && name[0] == 'f' && char.IsDigit(name[1]));
        }

        private static bool Free(KeyCode key)
        {
            return !On || real || key >= KeyCode.Mouse0 || (key >= KeyCode.F1 && key <= KeyCode.F15);
        }

        private static bool Name(string __0, ref bool __result)
        {
            if (Free(__0)) return true;
            __result = false;
            return false;
        }

        private static bool Code(KeyCode __0, ref bool __result)
        {
            if (Free(__0)) return true;
            __result = false;
            return false;
        }

        // Começou a escrever segurando uma tecla: para o jogo ela foi solta agora (senão a ação ficava presa)
        private static bool NameUp(string __0, ref bool __result)
        {
            if (Free(__0)) return true;
            __result = false;
            if (Time.frameCount == from)
            {
                real = true;
                try { __result = Input.GetKey(__0) || Input.GetKeyUp(__0); }
                finally { real = false; }
            }
            return false;
        }

        private static bool CodeUp(KeyCode __0, ref bool __result)
        {
            if (Free(__0)) return true;
            __result = false;
            if (Time.frameCount == from)
            {
                real = true;
                try { __result = Input.GetKey(__0) || Input.GetKeyUp(__0); }
                finally { real = false; }
            }
            return false;
        }

        // ================= eixos com teclado =================

        private static bool Keyboard(string axis)
        {
            return axis == "Horizontal" || axis == "Vertical" || axis == "Jump" || axis == "Pause" || axis == "Cancel";
        }

        public static float GetAxis(string axis) { return On && Keyboard(axis) ? 0f : Input.GetAxis(axis); }
        public static bool GetButton(string axis) { return !(On && Keyboard(axis)) && Input.GetButton(axis); }
        public static bool GetButtonDown(string axis) { return !(On && Keyboard(axis)) && Input.GetButtonDown(axis); }

        private static int swapped;

        private static IEnumerable<CodeInstruction> Swap(IEnumerable<CodeInstruction> code)
        {
            foreach (var ins in code)
            {
                var m = ins.opcode == OpCodes.Call ? ins.operand as MethodInfo : null;
                if (m != null && m.DeclaringType == typeof(Input) && (m.Name == "GetAxis" || m.Name == "GetButton" || m.Name == "GetButtonDown"))
                {
                    ins.operand = AccessTools.Method(typeof(TypingBlock), m.Name);
                    swapped++;
                }
                yield return ins;
            }
        }

        /// <summary>
        /// Fora do PatchAll de propósito: se um dia isto falhar, o resto do mod continua (escrever só passa a mexer no jogo).
        /// </summary>
        internal static void Install(Harmony harmony)
        {
            try
            {
                foreach (var name in new[] { "GetKey", "GetKeyDown", "GetKeyUp" })
                {
                    string up = name == "GetKeyUp" ? "Up" : "";
                    harmony.Patch(AccessTools.Method(typeof(Input), name, new[] { typeof(string) }), new HarmonyMethod(AccessTools.Method(typeof(TypingBlock), "Name" + up)));
                    harmony.Patch(AccessTools.Method(typeof(Input), name, new[] { typeof(KeyCode) }), new HarmonyMethod(AccessTools.Method(typeof(TypingBlock), "Code" + up)));
                }
                var swap = new HarmonyMethod(AccessTools.Method(typeof(TypingBlock), "Swap"));
                // Pausa (Esc), revistas, cartas, conserto do motor, balanço da cabeça, passos e pulo
                foreach (var t in new[] { typeof(MainMenuC), typeof(MagazineLogicC), typeof(LetterLogicC), typeof(EngineRepairKitC), typeof(HeadBobberC), typeof(FootstepsC) })
                    harmony.Patch(AccessTools.Method(t, "Update"), transpiler: swap);
                harmony.Patch(AccessTools.Method(typeof(RigidbodyControllerC), "FixedUpdate"), transpiler: swap);
                Plugin.Log.LogInfo("Escrita: o jogo fica sem teclado enquanto se escreve (" + swapped + " leituras de eixo trocadas).");
            }
            catch (Exception e) { Plugin.Log.LogError("Escrita: não deu para separar o teclado do jogo: " + e); }
        }
    }
}
