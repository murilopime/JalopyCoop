using HarmonyLib;
using JalopyCoop.UI;
using UnityEngine;

namespace JalopyCoop.Patches
{
    // O menu F7 fica por cima do jogo, mas o jogo lê o mouse direto: um clique em "Conectar" clicaria também no livro do menu
    // (Novo jogo, Continuar) ou no objeto atrás da folha. Com o mouse em cima da folha, o jogo não recebe o mouse.

    /// <summary>O livro e a caixa de ferramentas do menu principal.</summary>
    [HarmonyPatch(typeof(MenuMouseInteractionsC), "Update")]
    internal static class MainMenuClickPatch
    {
        private static bool Prefix(ref GameObject ___lastHitInteractor)
        {
            if (!CoopMenu.MouseOver) return true;
            if (___lastHitInteractor != null) ___lastHitInteractor.SendMessage("RaycastExit"); // apaga o brilho do livro
            ___lastHitInteractor = null;
            return false;
        }
    }

    /// <summary>Os botões do jogo (opções, pausa, novo jogo): nenhum está embaixo do mouse.</summary>
    [HarmonyPatch(typeof(UICamera), "Raycast", new[] { typeof(Vector3) })]
    internal static class GameButtonsClickPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (!CoopMenu.MouseOver) return true;
            __result = false;
            return false;
        }
    }

    /// <summary>Pegar e usar objetos no mundo.</summary>
    [HarmonyPatch(typeof(DragRigidbodyC), "Update")]
    internal static class WorldClickPatch
    {
        private static bool Prefix() { return !CoopMenu.MouseOver; }
    }
}
