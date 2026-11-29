using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Forge.Convert
{
    /// Game-specific fixes on top of the generic patcher. A recipe is picked by what the game's assemblies contain
    /// (product name + marker types), never by anything the user has to configure.
    public abstract class Recipe
    {
        public abstract string Name { get; }
        public abstract bool Matches(GameInfo g);
        /// Called for every shipped assembly; returns the number of patches applied.
        public abstract int Apply(Patcher.Ctx c, AssemblyDefinition asm);
    }

    public static class Recipes
    {
        static readonly Recipe[] All = { new PeoplePlayground() };

        public static IEnumerable<Recipe> For(GameInfo g) => All.Where(r => r.Matches(g));
        public static string Names(GameInfo g) => string.Join(", ", For(g).Select(r => r.Name));
    }

    /// People Playground (Studio Minus, Unity 2020.3). From the PPG iOS port's patcher, minus what only
    /// IL2CPP needed (Ceras and __makeref run as they are on the JIT).
    sealed class PeoplePlayground : Recipe
    {
        public override string Name => "ppg";
        public override bool Matches(GameInfo g) => g.Product == "People Playground";

        public override int Apply(Patcher.Ctx c, AssemblyDefinition asm)
        {
            if (asm.Name.Name != "Assembly-CSharp") return 0;
            var mod = c.Mod;
            int n = 0;
            // Application.isMobilePlatform -> false (the game quits on mobile when objects collide)
            foreach (var (m, ins) in Patcher.Calls(mod))
            {
                var mr = (MethodReference)ins.Operand;
                if (mr.DeclaringType.FullName == "UnityEngine.Application" && mr.Name == "get_isMobilePlatform")
                {
                    ins.OpCode = OpCodes.Ldc_I4_0;
                    ins.Operand = null;
                    n++;
                }
            }
            n += Patcher.FixPathLiterals(c);

            // Steam: never initialised (no popup about it either). Workshop upload refuses cleanly as "family shared".
            var steamInit = mod.GetType("SteamworksInitialiser");
            if (steamInit != null)
            {
                var awake = steamInit.Methods.FirstOrDefault(x => x.Name == "Awake");
                var isInit = steamInit.Fields.FirstOrDefault(x => x.Name == "IsInitialised");
                var core = mod.AssemblyReferences.FirstOrDefault(r => r.Name == "UnityEngine.CoreModule");
                if (awake != null && isInit != null && core != null)
                {
                    var objType = new TypeReference("UnityEngine", "Object", mod, core);
                    var ddol = new MethodReference("DontDestroyOnLoad", mod.TypeSystem.Void, objType);
                    ddol.Parameters.Add(new ParameterDefinition(objType));
                    var compType = new TypeReference("UnityEngine", "Component", mod, core);
                    var getGo = new MethodReference("get_gameObject", new TypeReference("UnityEngine", "GameObject", mod, core), compType) { HasThis = true };
                    awake.Body = new MethodBody(awake);
                    var il = awake.Body.GetILProcessor();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, getGo);
                    il.Emit(OpCodes.Call, ddol);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Stsfld, isInit);
                    il.Emit(OpCodes.Ret);
                    n++;
                }
                else c.Warn("SteamworksInitialiser.Awake/IsInitialised not found");
                n += Patcher.MakeNoOp(c, steamInit, "Update");
                n += Patcher.MakeNoOp(c, steamInit, "OnDestroy");
            }
            else c.Warn("SteamworksInitialiser not found");
            n += Patcher.MakeNoOp(c, mod.GetType("SteamWarningDialog"), "Update");
            n += Patcher.ReturnConst(c, mod.GetType("Utils"), "IsFamilyShared", 1);

            // Mod system off: the mod compiler (a separate desktop process over TCP) can't exist on iOS.
            var compilerClient = mod.GetType("CompilerClient");
            foreach (var name in new[] { "InitialiseConfig", "Start", "Stop", "Dispose" })
                n += Patcher.MakeNoOp(c, compilerClient, name);
            n += Patcher.MakeNoOp(c, mod.GetType("CompilerServerBehaviour"), "OnApplicationQuit");
            n += Patcher.ReturnNull(c, mod.GetType("ModLoader"), "LoadModAt");
            return n;
        }
    }
}
