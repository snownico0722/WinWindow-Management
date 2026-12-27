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
    def test_automatic_event_evidence_excludes_departures_and_uncertain_snapshots(self):
        event = lambda **signals: analysis.workspace_event("automatic-workspace", signals)
        for cause in ("Membership", "Membership, Focus", "Membership, Added", "Membership, Removed, Focus",
                      "Membership, Added, Removed, ForegroundAdded", "Restored, ForegroundAdded", "Geometry", "Order"):
            self.assertIsNone(event(WorkspaceCause=cause))
        self.assertIsNone(event(DecisionKind="Restore", WorkspaceCause="Focus"))
        self.assertIsNone(event(DecisionKind="Departure", WorkspaceCause="Focus"))
        self.assertEqual(event(WorkspaceCause="Order, Focus"), "ongoing")
        self.assertEqual(event(WorkspaceCause="Membership, Added, ForegroundAdded"), "opening")
        self.assertEqual(event(FirstPlacementWindow=7, WorkspaceCause="Membership"), "opening")

    def test_product_metrics_count_verified_requests_once_and_keep_missing_evidence_unknown(self):
        def report(*rows):
            recording = analysis.Recording()
            for row in rows:
                for name, sample in row.items():
                    recording.add(name, sample)
            return recording.report()["ProductMetrics"]

        failed = trial(3)
        failed["plans"]["Outcome"] = "intervened"
        metrics = report(trial(0), trial(1, kind="partial"), failed)
        self.assertEqual(metrics["VerifiedGeometryRequests"], 2)
        self.assertEqual(metrics["ReversedRequests"], ["r0"])
        self.assertEqual(metrics["ObservedReversalPercent"], 50)
        self.assertEqual(metrics["ManualCorrectionTrials"], 2)
        kept = report(trial(2, kind="keep"))
        self.assertEqual(kept["SearchedKeeps"], 1)
        self.assertEqual(kept["FeasibleMissRequests"], ["r2"])
        self.assertEqual(kept["ObservedFeasibleMissPercent"], 100)
        self.assertEqual(metrics["OutsideTaskWindowMoves"], 0)
        self.assertEqual(metrics["RequestToReceiptMs"]["P95"], 600)
        self.assertIsNone(report({"plans": trial(1)["plans"]})["ObservedReversalPercent"])
        self.assertIsNone(report(failed)["FirstRequestToLastReceiptMs"])

    def test_repeat_scope_and_unrelated_moves_are_measured_from_actual_geometry(self):
        from copy import deepcopy
        first = trial(0)["plans"]
        again = deepcopy(first)
        again["RequestId"] = "again"
        again["Before"] = deepcopy(first["Actual"])
        again["Before"]["Time"] = "2026-01-01T00:00:03+00:00"
        again["Actual"]["Time"] = "2026-01-01T00:00:04+00:00"
        for frame in (again["Before"], again["Actual"]):
            third = deepcopy(frame["Windows"][1])
            third.update(Id=3, ZOrder=2)
            frame["Windows"].append(third)
        again["Actual"]["Windows"][2]["Rect"] = box(740)
        again["Targets"] = [{"Id": 3, "Target": box(740)}]
        r = analysis.Recording()
        for plan in (again, first, deepcopy(first)):
            r.add("plans", plan)
        m = r.report()["ProductMetrics"]
        self.assertEqual(m["OutsideTaskWindowMoves"], 1)
        self.assertEqual(m["RepeatedRequests"], ["again"])
        self.assertEqual(m["FirstRequestToLastReceiptMs"], {"Count": 1, "P50": 2900, "P95": 2900})

    def test_reversals_and_missed_assistance_are_opposite_and_event_specific(self):
        trials = [trial(i, kind="keep" if i % 2 else "undo", cause="Membership, Added, ForegroundAdded" if i % 2 else "Focus")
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
        swapped = projected(40)
        swapped["s3", "r3", False]["RuleBindings"][0]["Windows"].reverse()
        self.assertEqual(analysis._measure_personal_rule("RolePairs", 0, rules["RolePairs"][0], targets,
                         projected(400), projected(130), swapped)["MissingEvidence"], ["Relation"])
        crossed = projected(40)
        crossed["s3", "r3", False]["ProjectedWindows"][1]["Rect"] = box(10)
        self.assertEqual(analysis._measure_personal_rule("RolePairs", 0, rules["RolePairs"][0], targets,
                         projected(400), projected(130), crossed)["Regressed"], ["Relation"])

    def test_personal_threshold_on_independent_workspace_requests(self):
        # 使用与布局引擎门槛测试相同的宽度缺额。合成用户每次都手动恢复，不能用这个对照推算实际误动率。
        rows = []
        # 第一组原本已有 800 DIP 的可读宽度。第二组宽度仍未达标，应真正比较候选。
        for i, (target, recent, shortage) in enumerate([(790, 0, 50)] * 12 + [
                (target, recent, shortage) for target in (941, 790)
                for recent in (0, .5, 1) for shortage in range(12, 81, 2)]):
            item = trial(i, session="train" if i < 12 else "later")
            plan, adj = item["plans"], item["adjustments"]
            wid = adj["WindowId"]
            plan["Version"] = 19
            if target == 790:
                plan["Signals"]["Hints"] = [{"Id": wid, "UsefulWidthDip": target}]
            plan["Signals"].update(Companion=0, Switches=0, Attention={str(wid): {
                "Recency": 1, "Dwell": 1, "Input": .9, "Foreground": True, "RecentSystemPlacement": recent}})
            plan["Groups"][0].update(Ids=[wid], AxisCoverage=[])
            adj["WorkArea"].update(X=-1920, Width=1920, Height=1080)
            # 一次序列化会同时保留端点、真实手势、提交目标及回执中的同一外框。
            for geometry in (adj["PriorPlacement"]["Before"], adj["End"], adj["Start"]):
                geometry.update(X=-1870, Y=45, Height=710, Width=target if geometry is adj["Start"] else target - shortage)
            for frame in (plan["Before"], plan["Actual"], adj["StartContext"], adj["EndContext"],
                          adj["SettledContext"], item["activity"]["Frame"]):
                frame["Windows"] = frame["Windows"][:1]
                frame["Windows"][0]["VisibleRatio"] = 1.
            rows.append(item)
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "changes.zip"
            write_archive(path, rows)
            result = analysis.propose([path])
            # 每档的 12、14、16、18 像素低于 1% 工作区宽度。仍需回放，不能当作拒绝票。
            self.assertEqual(result["PersonalEvidence"]["Holdout"], 2 * 93)
            self.assertEqual(result["Split"]["CutoffTime"], rows[12]["plans"]["Before"]["Time"])
            command = self.model_command()
            replay = analysis.replay_proposal([path], result, command)
            session = replay["Comparison"]["Sessions"]["later"]
            actions = session["Assumptions"]["resizable"]["Requests"]
            self.assertEqual(len(actions), 210)
            comfortable = [r for r in actions if int(r["RequestId"][1:]) < 117]
            self.assertEqual(len(comfortable), 105)
            self.assertTrue(all(r["BaselineMoveCount"] == r["CandidateMoveCount"] == 0 for r in comfortable))
            default = sum(r["BaselineMoveCount"] for r in actions)
            personal = sum(r["CandidateMoveCount"] for r in actions)
            previous = None
            old_dll = Path(__file__).resolve().parents[2] / ".previous-layout" / "tests" / "LayoutModel" / "bin" / "Release" / "net10.0" / "LayoutModel.dll"
            if old_dll.exists():
                holdout, blank = Path(tmp) / "held.zip", Path(tmp) / "default.json"
                analysis.write_holdout([path], analysis.stamp(result["Split"]["CutoffTime"]), holdout)
                analysis.write_rules(blank, {"Version": 1})
                old_path, new_path = Path(tmp) / "old.jsonl", Path(tmp) / "new.jsonl"
                for engine, output in ((old_dll, old_path), (command[-1], new_path)):
                    output.write_bytes(subprocess.check_output(["dotnet", str(engine), str(holdout), str(blank)]))
                before = analysis.compare(old_path, new_path)
                self.assertTrue(before["CompletePairing"])
                history = before["Sessions"]["later"]["Assumptions"]["resizable"]["Requests"]
                previous = sum(r["BaselineMoveCount"] for r in history)
                self.assertEqual(default, sum(r["CandidateMoveCount"] for r in history))
            print(f"Personal pricing, later session: old default={previous}, default={default}, learned={personal}, "
                  f"history={session['ObservedOnRecordedDesktop']}, counterexamples={sum(bool(r['Harm']) for r in actions)}, "
                  f"reference losses={session['Assumptions']['resizable']['Summary']['ReferenceVisibilityLosses']}")
            self.assertEqual(replay["Status"], "passed")
            self.assertLess(personal, default)
            self.assertGreater(personal, 0)
            self.assertEqual(replay["RuleCoverage"][0]["Measured"], {"Intervention": 186})

    def model_command(self):
        dll = Path(__file__).resolve().parents[1] / "LayoutModel" / "bin" / "Release" / "net10.0" / "LayoutModel.dll"
        if not (shutil.which("dotnet") and dll.exists()):
            self.skipTest("Build LayoutModel in Release to run the engine integration check")
        return ["dotnet", str(dll)]

    def test_layout_model_can_read_generated_rules_and_replay_role_binding(self):
        command = self.model_command()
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

    def test_unseen_pair_moves_toward_the_manual_side_in_engine(self):
        # 首次遇到的编辑窗从左侧挡住阅读窗。只提供角色选择，观察右侧手摆能否跨应用复现。
        rows = [trial(i, kind="keep", roles=True) for i in range(4)]
        for item in rows:
            plan, adj = item["plans"], item["adjustments"]
            plan["Before"]["Windows"][0]["Rect"]["X"] = adj["Start"]["X"] = 80
            adj["End"]["X"] = 900
            for frame in (plan["Before"], plan["Actual"], adj["StartContext"], adj["EndContext"],
                          adj["SettledContext"], item["activity"]["Frame"]):
                frame["Windows"][1]["Rect"]["X"] = 180
            plan["Groups"][0]["AxisCoverage"][0].update(Generated=[80], Feasible=[80])
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "roles.zip"
            write_archive(path, rows)
            result = analysis.propose([path])
            rules = result["CompiledRules"]
            self.assertEqual(rules["Pairs"] + rules["AppSlots"] + rules["Scenes"], [])
            self.assertEqual(rules["RolePairs"][0]["FirstSide"], "right")
            replay = analysis.replay_proposal([path], result, self.model_command())
            checks = replay.get("RuleCoverage", []) + replay.get("PendingRules", [])
            change = replay["Comparison"]["Sessions"]["s3"]["Assumptions"]["resizable"]["Requests"][0]
            print(f"Role transfer on unseen pair: {checks}, moves={change['ChangedTargets']}")
            editor = rows[-1]["adjustments"]["WindowId"]
            for assumption in ("fixed", "resizable"):
                actual = replay["Comparison"]["Sessions"]["s3"]["Assumptions"][assumption]["Requests"][0]
                self.assertEqual(actual["CandidateMoveCount"], 1)
                self.assertEqual([t["Id"] for t in actual["ChangedTargets"] if t["CandidateTarget"]], [editor],
                                 "the reader can stay in place while the editor moves right")
            self.assertEqual(replay["Status"], "passed")
            self.assertEqual(checks[0]["Measured"], {"Relation": 1})
            self.assertLess(checks[0]["HeldRequests"][0]["WorstDelta"], 0)
