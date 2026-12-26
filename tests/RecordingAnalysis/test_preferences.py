"""Anonymous single-display recordings, including negative controls for each learned preference."""

from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from zipfile import ZipFile

from test_analyze_recording import analysis


def box(x, width=700):
    return {"X": x, "Y": 20, "Width": width, "Height": 860}


def trial(number, *, kind="undo", roles=False, session=None, cause="Focus", app=None):
    session = session or f"s{number}"
    time = lambda tick: (datetime(2026, 1, 1, tzinfo=timezone.utc) + timedelta(minutes=number, milliseconds=tick)).isoformat()
    work = {"X": 0, "Y": 0, "Width": 1600, "Height": 900}
    original, submitted, manual = {
        "undo": (box(40), box(400), box(40)),
        "partial": (box(40), box(400), box(220)),
        "further": (box(40), box(400), box(630)),
        "resize": (box(40, 500), box(40, 800), box(40, 650)),
        "wider": (box(40, 500), box(40, 800), box(40, 950)),
        "keep": (box(400), box(400), box(40)),
        "opposite": (box(40), box(400), box(890)),
    }[kind]
    wid, peer = 2*number+1, 2*number+2
    request = f"r{number}"
    keys = app or (f"{wid:024X}", f"{peer:024X}")

    def frame(tick, geometry):
        return {"Time": time(tick), "Truncated": False, "Displays": [{"Bounds": work, "WorkArea": work}],
                "Windows": [{"Id": handle, "Rect": rect, "AppKey": key, "Dpi": 96, "ZOrder": i,
                             "WorkArea": work, "Manageable": True, "VisibleRatio": .8, "Foreground": i == 0,
                             "Resizable": True, "Topmost": False}
                            for i, (handle, rect, key) in enumerate(((wid, geometry, keys[0]), (peer, box(850), keys[1])))]}

    keep = kind == "keep"
    link = None if keep else {"RequestId": request, "Before": original, "Submitted": submitted, "ElapsedMs": 1150}
    group = {"Ids": [wid, peer], "Selected": "keep" if keep else "arrange", "Candidates": [],
             "AxisCoverage": [{"WindowIndex": 0, "Axis": "X", "Generated": [40, 400], "Feasible": [40, 400]}]}
    signals = {"Main": wid, "Companion": peer, "Switches": 3, "FocusEvidence": "recent-switch-pair",
               "WorkspaceCause": cause, "Hints": [], "Placements": [],
               "InstanceUses": {str(wid): "editing", str(peer): "reading"} if roles else {}}
    plan = {"Session": session, "Version": 12, "RequestId": request, "Trigger": "automatic-workspace",
            "Outcome": "kept-original" if keep else "observed-match", "Signals": signals, "Groups": [group],
            "Targets": [] if keep else [{"Id": wid, "Target": submitted}], "Layers": [], "ApplyNotes": [],
            "Before": frame(1100, original), "Actual": frame(1700, submitted)}
    gestures = {"Session": session, "Version": 1, "Time": time(2600), "Events": [
        {"GestureId": wid, "WindowId": wid, "Stage": stage, "Tick": tick, "Frame": geometry,
         "WorkArea": work, "Dpi": 96, "AutomationMarked": False, "Prior": link}
        for stage, tick, geometry in (("start", 2300, submitted), ("release", 2600, manual))]}
    adjustment = {"Session": session, "Version": 6, "Time": time(2600), "GestureId": wid, "WindowId": wid,
                  "TrialFirstGestureId": wid, "Outcome": "stable", "Dpi": 96, "Start": submitted, "End": manual,
                  "StartContext": frame(2300, submitted), "EndContext": frame(2600, manual), "Neighbors": [],
                  "SettledContext": frame(3500, manual), "WorkArea": work, "StartWorkArea": work,
                  "AfterRequest": request if link else None, "PriorPlacement": link, "DurationMilliseconds": 300,
                  "EligiblePlacementAxes": ["position"] if roles else [],
                  "StartUsage": {"Foreground": wid, "JointPeer": peer, "TextFocus": True,
                                 "Playing": [], "Scrolling": [peer]} if roles else None}
    activity = {"Session": session, "Version": 7, "Time": time(2000), "Tick": 2000, "GeometryTick": 2000,
                "Frame": frame(2000, submitted), "Windows": []}
    focus = {"Session": session, "Version": 1, "FocusCoverage": {
        "Status": "observed", "FromTick": 1000, "ToTick": 3000, "InitialId": wid, "ObservedEndId": wid,
        "Events": [], "OmittedEvents": 0}}
    return {"plans": plan, "gestures": gestures, "adjustments": adjustment, "activity": activity, "focus": focus}


def write_archive(path, trials):
    with ZipFile(path, "w") as archive:
        for name in trials[0]:
            archive.writestr(f"{name}-1.jsonl", "".join(json.dumps(t[name]) + "\n" for t in trials))


def propose(trials, **options):
    with tempfile.TemporaryDirectory() as tmp:
        path = Path(tmp) / "personal.zip"
        write_archive(path, trials)
        return analysis.propose([path, path], **options)


class PreferenceTests(unittest.TestCase):
    def test_reversals_and_missed_assistance_are_opposite_and_event_specific(self):
        trials = [trial(i, kind="keep" if i % 2 else "undo", cause="Membership, Focus" if i % 2 else "Focus")
                  for i in range(8)]
        result = propose(trials)
        costs = {s["WorkspaceEvent"]: s["Weights"] for s in result["CompiledRules"]["Scenes"]}
        self.assertLess(costs["ongoing"]["Intervention"], 1)
        self.assertGreater(costs["opening"]["Intervention"], 1)
        self.assertEqual(set(costs["ongoing"]), {"Intervention"})
        self.assertEqual(result["PersonalEvidence"]["SplitUnit"], "session")
        self.assertEqual(result["PersonalEvidence"]["Discovery"], 6)
        self.assertEqual(result["PersonalEvidence"]["Holdout"], 2)
        self.assertEqual(result["Split"]["CutoffTime"], trials[6]["plans"]["Before"]["Time"])
        self.assertEqual(result["CompiledRules"]["Version"], 9)
        self.assertEqual(propose(trials, holdout_fraction=0)["CompiledRules"]["Version"], 8)

    def test_action_prices_separate_move_resize_and_common_cost(self):
        for first, second, expected in [("partial", "resize", {"Interruption": 1}),
                                        ("further", "resize", {"Continuity": -1, "Reflow": 1}),
                                        ("wider", "wider", {"Reflow": -1})]:
            rows = [trial(i, kind=first if i % 2 else second, session="one") for i in range(8)]
            result = propose(rows)
            self.assertEqual(result["PersonalEvidence"]["SplitUnit"], "chronological")
            weights = result["CompiledRules"]["Scenes"][0]["Weights"]
            self.assertEqual(weights.keys(), expected.keys())
            for field, sign in expected.items():
                self.assertGreater((weights[field] - 1) * sign, 0)
                self.assertTrue(.5 <= weights[field] <= 2)

    def test_cost_excludes_failed_or_ambiguous_interventions_and_unchanged_search(self):
        rows = [trial(i, kind="keep" if i >= 9 else "undo") for i in range(13)]
        rows[0]["plans"]["SubmitGuard"] = "task-changed"
        rows[1]["gestures"]["Events"][0]["AutomationMarked"] = True
        rows[2]["plans"]["Actual"]["Windows"][0]["Rect"] = box(380)
        rows[3]["adjustments"]["PriorPlacement"]["ElapsedMs"] = 31000
        rows[4]["plans"]["Layers"] = [[9, 10]]
        rows[5]["plans"]["Signals"]["Navigation"] = {"Hops": [{"Source": 1}]}
        rows[6]["plans"]["Targets"].append({"Id": 14, "Target": box(850)})
        rows[7]["adjustments"]["PriorPlacement"]["RequestId"] = "other"
        rows[8]["plans"]["Trigger"] = "explicit"
        rows[9]["plans"]["Groups"][0]["AxisCoverage"][0]["Feasible"] = [400]
        rows[10]["plans"]["Groups"][0].update(AxisCoverage=[], Task={"Limits": ["verified-repeat"]})
        rows[11]["plans"]["Proposal"] = {"Targets": [{"Id": 23, "Target": box(30)}]}
        rows[12]["plans"]["Signals"].pop("WorkspaceCause")
        result = propose(rows)
        self.assertEqual(result["PersonalEvidence"]["Discovery"], 0)
        self.assertEqual(result["CompiledRules"]["Version"], 8)
        self.assertFalse(propose([trial(i, kind="undo" if i < 3 else "keep") for i in range(4)])["CompiledRules"]["Scenes"])

    def test_role_pair_needs_diverse_apps_and_consistent_unseen_use(self):
        rows = [trial(i, kind="keep", roles=True) for i in range(4)]
        result = propose(rows)
        rules = result["CompiledRules"]
        self.assertEqual(rules["RolePairs"], [{"FirstRole": "editing", "SecondRole": "reading",
                                               "OnlyWhenPaired": True, "FirstSide": "left", "Overlap": 0.}])
        self.assertEqual(rules["Pairs"] + rules["AppSlots"], [])
        self.assertEqual(len(result["PersonalEvidence"]["HeldTargets"]), 2)
        overlap = propose([trial(i, kind="partial", roles=True) for i in range(4)])
        self.assertAlmostEqual(overlap["CompiledRules"]["RolePairs"][0]["Overlap"], .10, places=3)
        same = ("A"*24, "B"*24)
        not_diverse = [trial(i, kind="keep", roles=True, app=same) for i in range(3)] + rows[3:]
        known = rows[:3] + [trial(3, kind="keep", roles=True, app=(f"{1:024X}", f"{2:024X}"))]
        contradicts = rows[:3] + [trial(3, kind="opposite", roles=True)]
        for trials, reason in [(not_diverse, "insufficient-cross-app-evidence"), (known, "no-unseen-app-in-holdout"),
                               (contradicts, "contradictory-role-holdout")]:
            result = propose(trials)
            self.assertFalse(result["CompiledRules"].get("RolePairs"))
            self.assertIn(reason, {r["RejectionReason"] for r in result["RejectedCandidates"]})

    def test_role_proof_requires_joint_use_and_manual_position(self):
        rows = [trial(i, kind="keep", roles=True) for i in range(5)]
        for row in rows:
            row["adjustments"]["StartUsage"].update(JointPeer=0, Scrolling=[])
        self.assertFalse(propose(rows)["CompiledRules"].get("RolePairs"))
        for row in rows:
            adj = row["adjustments"]
            adj["StartUsage"].update(JointPeer=adj["WindowId"]+1, Playing=[adj["WindowId"]+1])
            adj["EligiblePlacementAxes"] = ["width"]
        self.assertFalse(propose(rows)["CompiledRules"].get("RolePairs"))
        for row in rows:
            adj = row["adjustments"]
            adj.update(EligiblePlacementAxes=["position"], Outcome="assisted-release",
                       SettledContext=adj["StartContext"])
            adj["StartUsage"]["TextFocus"] = False
            row["activity"]["Windows"] = [{"Id": adj["WindowId"], "ActivityHint": "game-like-interaction"}]
        role = propose(rows)["CompiledRules"]["RolePairs"][0]
        self.assertEqual((role["FirstRole"], role["SecondRole"]), ("game", "media"))
        for row in rows:
            row["activity"]["Tick"] = 2800
        self.assertEqual(propose(rows)["CompiledRules"]["RolePairs"][0]["FirstRole"], "foreground")

    def test_held_replay_requires_both_assumptions_and_rule_specific_gain(self):
        result = propose([trial(i, kind="keep", roles=True) for i in range(4)])
        targets = result["PersonalEvidence"]["HeldTargets"]
        rules = result["CompiledRules"]

        def projected(x):
            return {("s3", "r3", resize): {"InputFingerprint": "same", "Truncated": False,
                    "ProjectedWindows": [{"Id": 7, "Rect": box(x)}, {"Id": 8, "Rect": box(850)}],
                    "SceneEffects": [{"Rule": "auto-ongoing"}],
                    "RuleBindings": [{"Field": "RolePairs", "Index": 0, "Windows": [7, 8], "Axes": ["Relation"]}]}
                    for resize in (False, True)}

        for field, axis in (("RolePairs", "Relation"), ("Scenes", "Intervention")):
            def measure(without, actual):
                return analysis._measure_personal_rule(field, 0, rules[field][0], targets, projected(400), without, actual)
            improved = measure(projected(130), projected(40))
            self.assertEqual(improved["Measured"], {axis: 1})
            self.assertFalse(improved["MissingEvidence"] or improved["Regressed"])
            self.assertEqual(measure(projected(40), projected(40))["MissingEvidence"], [axis])
            self.assertEqual(measure(projected(40), projected(90))["Regressed"], [axis])
            missing = projected(40)
            missing.pop(("s3", "r3", False))
            self.assertEqual(measure(projected(130), missing)["MissingEvidence"], [axis])

    def test_layout_model_can_read_generated_rules_and_replay_role_binding(self):
        dll = Path(__file__).resolve().parents[1] / "LayoutModel" / "bin" / "Release" / "net10.0" / "LayoutModel.dll"
        if not (shutil.which("dotnet") and dll.exists()):
            self.skipTest("Build LayoutModel in Release to run the engine integration check")
        command = ["dotnet", str(dll)]
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "personal.zip"
            write_archive(path, [trial(i, kind="keep", roles=True) for i in range(4)])
            result = analysis.propose([path])
            rules = Path(tmp) / "candidate.json"
            analysis.write_rules(rules, result["CompiledRules"])
            validated = subprocess.check_output([*command, "--validate", str(rules)])
            self.assertEqual(json.loads(validated)["RolePairs"], 1)
            output = subprocess.check_output([*command, str(path), str(rules), "s3", str(rules)])
            rows = [json.loads(line) for line in output.splitlines() if line.startswith(b"{")]
            requests = [row for row in rows if row.get("RequestId") == "r3"]
            self.assertEqual(len(requests), 2)
            for row in requests:
                self.assertIn("auto-ongoing", [s["Rule"] for s in row.get("SceneEffects") or []])
                self.assertIn({"Field": "RolePairs", "Index": 0, "Windows": [7, 8], "Axes": ["Relation"]},
                              row.get("RuleBindings") or [])
            replay = analysis.replay_proposal([path], result, command)
            self.assertTrue(replay["Comparison"]["CompletePairing"])
            self.assertEqual(set(replay["Comparison"]["Sessions"]), {"s3"})
            measured = replay.get("RuleCoverage", []) + replay.get("PendingRules", [])
            self.assertEqual({r["Field"] for r in measured}, {"RolePairs", "Scenes"})
