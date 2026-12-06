using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Godot;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.GameMenus;

namespace MelvorAgentBridge;

/// <summary>Finds the open character's Game through the in-game screen. Main thread only.</summary>
public static class GameLocator
{
    static GameView? s_view;
    static ulong s_lastScanMs;

    // GameView keeps the loaded Game in a private property; read it directly (no reflection at run time).
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Game")]
    static extern Game? GetGame(GameView view);

    public static Game? Current(SceneTree tree)
    {
        if (s_view != null && (!GodotObject.IsInstanceValid(s_view) || !s_view.IsInsideTree())) s_view = null;
        if (s_view == null)
        {
            ulong now = Time.GetTicksMsec();
            if (now - s_lastScanMs < 2000) return null;   // the tree walk is not free: at most every 2 s
            s_lastScanMs = now;
            s_view = Find(tree.Root);
        }
        if (s_view == null) return null;
        Game? g = GetGame(s_view);
        return g is { IsSaveLoaded: true } ? g : null;
    }

    static GameView? Find(Node root)
    {
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Node n = stack.Pop();
            if (n is GameView v) return v;
            for (int i = n.GetChildCount(includeInternal: true) - 1; i >= 0; i--) stack.Push(n.GetChild(i, includeInternal: true));
        }
        return null;
    }
}
