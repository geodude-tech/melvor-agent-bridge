using MelvorAgentBridge;

int failures = 0;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) failures++; }

// Reference: Beastcrafting BoneCasing — 1 Bone, 3000 ms, Steps 1.
var bone = RunoutMath.Compute(
    new[] { new RunoutCost("Bone", 10, 1) },
    intervalS: 3, stepsPerCraft: 1, remainingStepsThisCraft: 1, cycleSLeft: 0.78);
Check(bone != null && bone.CraftsLeft == 10 && bone.LimitingInput == "Bone"
    && bone.Inputs.Count == 1 && bone.Inputs[0] is { Id: "Bone", Have: 10, PerCraft: 1 }
    && bone.EtaS == Math.Round(0.78 + 9 * 3.0, 2),
    "1-input recipe: BoneCasing, 10 bones, crafts_left 10, eta uses cycle_s_left + 9 full crafts");

var boneOne = RunoutMath.Compute(
    new[] { new RunoutCost("Bone", 1, 1) },
    intervalS: 3, stepsPerCraft: 1, remainingStepsThisCraft: 1, cycleSLeft: 1.5);
Check(boneOne != null && boneOne.CraftsLeft == 1 && boneOne.EtaS == 1.5,
    "1-input recipe: last craft eta is the current cycle_s_left");

var boneEmpty = RunoutMath.Compute(
    new[] { new RunoutCost("Bone", 0, 1) },
    intervalS: 3, stepsPerCraft: 1, remainingStepsThisCraft: 1, cycleSLeft: 0);
Check(boneEmpty != null && boneEmpty.CraftsLeft == 0 && boneEmpty.EtaS == 0,
    "1-input recipe: no bones left, crafts_left 0, eta_s 0");

// Reference: RabbitFootNecklace — RabbitFoot + SilverBar + String, 3000 ms, Steps 5.
var necklace = RunoutMath.Compute(
    new[]
    {
        new RunoutCost("RabbitFoot", 12, 1),
        new RunoutCost("SilverBar", 4, 1),
        new RunoutCost("String", 20, 1),
    },
    intervalS: 3, stepsPerCraft: 5, remainingStepsThisCraft: 5, cycleSLeft: 3);
Check(necklace != null && necklace.CraftsLeft == 4 && necklace.LimitingInput == "SilverBar"
    && necklace.Inputs.Count == 3
    && necklace.EtaS == Math.Round(3.0 + 4 * 3.0 + 3 * 5 * 3.0, 2),
    "multi-input recipe: RabbitFootNecklace limited by SilverBar (4), eta uses Steps 5");

var leather = RunoutMath.Compute(
    new[] { new RunoutCost("Leather", 20, 7) },
    intervalS: 3, stepsPerCraft: 6, remainingStepsThisCraft: 2, cycleSLeft: 1.2);
Check(leather != null && leather.CraftsLeft == 2 && leather.LimitingInput == "Leather"
    && leather.EtaS == Math.Round(1.2 + 1 * 3 + 1 * 6 * 3, 2),
    "HardLeatherBody: 7 Leather per craft, Steps 6, 2 steps left of the current craft");

var dagger = RunoutMath.Compute(
    new[] { new RunoutCost("DawnsteelBar", 14, 2) },
    intervalS: 3, stepsPerCraft: 7, remainingStepsThisCraft: 7, cycleSLeft: 3);
Check(dagger != null && dagger.CraftsLeft == 7 && dagger.EtaS == Math.Round(3.0 + 6 * 3.0 + 6 * 7 * 3.0, 2),
    "DawnsteelDagger: Steps 7 included in eta_s");

// Gathering: Woodcutting MagicTree has no input cap.
Check(RunoutMath.Compute(null, 3, 1, 1, 1) == null, "null gathering case: no inputs -> runout null");
Check(RunoutMath.Compute(Array.Empty<RunoutCost>(), 3, 1, 1, 1) == null, "null gathering case: empty inputs -> runout null");

// Unresolved cost: never guess.
Check(RunoutMath.Compute(new[] { new RunoutCost("Bone", 10, 0) }, 3, 1, 1, 1) == null,
    "per_craft 0 is unresolved: null, not a guess");

// eta_s stays null when remaining steps of a multi-step craft are unknown.
var noRemain = RunoutMath.Compute(
    new[] { new RunoutCost("Leather", 21, 7) },
    intervalS: 3, stepsPerCraft: 6, remainingStepsThisCraft: null, cycleSLeft: 1);
Check(noRemain != null && noRemain.CraftsLeft == 3 && noRemain.EtaS == null,
    "multi-step recipe with unknown remaining steps: crafts_left set, eta_s null");

Check(RunoutMath.StopReason(false, false, false) == "out_of_inputs", "stop reason: cannot afford next craft -> out_of_inputs");
Check(RunoutMath.StopReason(true, true, false) == "user_stopped", "stop reason: queue stop -> user_stopped");
Check(RunoutMath.StopReason(true, false, true) == "user_stopped", "stop reason: bridge /skill/stop -> user_stopped");
Check(RunoutMath.StopReason(true, false, false) == "unknown", "stop reason: otherwise unknown");
Check(RunoutMath.StopReason(null, false, false) == "unknown", "stop reason: affordability unknown -> unknown");
Check(RunoutMath.StopReason(false, true, true) == "out_of_inputs", "stop reason: out of inputs wins over a queued stop");

Console.WriteLine(failures == 0 ? "\nALL RUNOUT CHECKS PASSED" : $"\n{failures} RUNOUT CHECK(S) FAILED");
return failures == 0 ? 0 : 1;
