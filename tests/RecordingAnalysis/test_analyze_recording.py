"""Run with python -m unittest discover -s tests/RecordingAnalysis."""

import importlib.util
import json
import math
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

SCRIPT = Path(__file__).resolve().parents[2] / ".agents/skills/winwindow-personalization/analyze_recording.py"
spec = importlib.util.spec_from_file_location("analyze_recording", SCRIPT)
analysis = importlib.util.module_from_spec(spec)
spec.loader.exec_module(analysis)


class RecordingAnalysisTests(unittest.TestCase):
    def test_fit_mouse_uses_exposure_and_preserves_existing_rules(self):
        frame = {"X": 320, "Y": 0, "Width": 480, "Height": 500}
        geometry = {"Frame": frame, "WorkArea": {"X": 0, "Y": 0, "Width": 1600, "Height": 900},
                    "Dpi": 96, "Occluders": [{"X": 320, "Y": 0, "Width": 480, "Height": 28}]}
        zone, availability = analysis.mouse_region_shares(geometry, {"X": 327, "Y": 195})
        self.assertEqual((zone, availability), (1, [0, 1, 1, 1]))
        def rows(session):
            result = []
            for i in range(20):
                start = i * 700
                click = {"X": 327, "Y": 180 + i}
                positions = [35, 110, 182, 234, 278, 302, 320, 325]
                samples = [{"Tick": start + j * 21, "Point": {"X": x, "Y": click["Y"]}}
                           for j, x in enumerate(positions)]
                motion = {"Samples": samples, "Geometry": geometry, "Source": 1, "SourceDpi": 96}
                result.append({"Session": session, "Sequence": i * 2 + 1, "Tick": start + 151, "Kind": "pointer-click",
                               "Handle": "0x2", "Point": click, "PointerMotion": motion})
                result.append({"Session": session, "Sequence": i * 2 + 2, "Tick": start + 450, "Kind": "pointer-settled",
                               "Handle": "0x2", "Point": click, "PointerMotion": {**motion, "Samples": [
                                   {**sample, "Tick": sample["Tick"] + 150} for sample in samples]}})
            return result
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "recording.zip"
            with ZipFile(path, "w") as archive:
                archive.writestr("compiled-rules.json", json.dumps({"Version": 7, "MediaOverlap": .23, "Pairs": []}))
                archive.writestr("pointer-stream-1.jsonl", "\n".join(
                    json.dumps({"Session": sess, "Events": rows(sess)}) for sess in ("s1", "s2")))
            rules, report = analysis.fit_mouse([path])
        self.assertEqual((rules["Version"], rules["MediaOverlap"]), (8, .23))
        self.assertEqual(report["Split"], "held-out-session")
        self.assertEqual(report["DiscoverySessions"], ["s1"])
        self.assertEqual(report["HoldoutSessions"], ["s2"])
        self.assertEqual(report["Holdout"]["Switch"], 20)
        self.assertGreater(rules["Mouse"]["LandingWeights"][1], rules["Mouse"]["LandingWeights"][0])
        self.assertLessEqual(report["PhaseValidation"]["PersonalLogLoss"], report["PhaseValidation"]["SharedLogLoss"])
        self.assertIn("PhaseWeights", rules["Mouse"])

    def test_pointer_report_keeps_settled_paths_out_of_click_outcomes(self):
        recording = analysis.Recording()
        samples = [{"Tick": 10}, {"Tick": 26}, {"Tick": 52}]
        for event in [
            {"Sequence": 1, "Tick": 70, "Kind": "pointer-prediction",
             "PointerPrediction": {"Outcome": "hit", "LeadMs": 10},
             "PointerMotion": {"Samples": samples, "Geometry": {"Dpi": 96}}},
            {"Sequence": 2, "Tick": 210, "Kind": "pointer-settled", "PointerMotion": {"Samples": samples}},
            {"Sequence": 3, "Tick": 400, "Kind": "pointer-prediction", "PointerPrediction": {"Outcome": "abstained"}},
            {"Sequence": 4, "Tick": 500, "Kind": "pointer-layout-deferred"},
        ]:
            recording.add("interactions", event)
        report = recording.report()["PointerApproach"]
        self.assertEqual(report["Outcomes"], {"hit": 1, "abstained": 1})
        self.assertEqual(report["Paths"], {"pointer-prediction": 1, "pointer-prediction-with-geometry": 1, "pointer-settled": 1})
        self.assertEqual(report["CoveredLabeledPercent"], 50)
        self.assertEqual(report["MotionSampleGapMs"], {"Count": 4, "P50": 16, "P95": 26})
        self.assertEqual(report["Deferrals"], 1)

    def test_short_switch_still_provides_a_distance_and_landing(self):
        target = {"X": 400, "Y": 175}
        geometry = {"Frame": {"X": 390, "Y": 80, "Width": 480, "Height": 420},
                    "WorkArea": {"X": 0, "Y": 0, "Width": 1600, "Height": 900}, "Dpi": 96}
        motion = {"Source": 1, "SourceDpi": 96, "Geometry": geometry, "Samples": [
            {"Tick": 100, "Point": {"X": 230, "Y": 175}},
            {"Tick": 116, "Point": {"X": 386, "Y": 175}},
        ]}
        result = analysis.mouse_examples([{"Kind": "pointer-click", "Handle": "0x2", "Tick": 120,
                                           "Point": target, "PointerMotion": motion}])
        self.assertEqual(result, ([(1, [1, 1, 1, 1])], [170], [], [], []))

    def test_phase_baseline_uses_shared_normalization(self):
        phase_rows = [(0, (.2, .85, 30, .9, .2, 1, .05, .95)),
                      (1, (1.3, 1.1, 23, .9, .3, 0, .05, .95)),
                      (2, (.1, .98, 12, .9, .4, 0, 1, 0))] * 8
        measured = ([], [150] * 8, phase_rows, [4] * 12, [(True, .85), (False, .96)] * 8)
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "recording.zip"
            with ZipFile(path, "w") as archive:
                archive.writestr("pointer-stream-1.jsonl", "\n".join(
                    json.dumps({"Session": session, "Sequence": 1, "Tick": 250, "Kind": "pointer-click",
                                "PointerMotion": {"Samples": []}}) for session in ("training", "validation")))
            with patch.object(analysis, "mouse_examples", return_value=measured):
                rules, report = analysis.fit_mouse([path])
        self.assertNotEqual(rules["Mouse"]["BrakeRatio"], .8)
        expected = sum(-math.log(analysis.shared_phase(analysis.phase_vector(features, 12, .8))[label])
                       for label, features in phase_rows) / len(phase_rows)
        self.assertAlmostEqual(report["PhaseValidation"]["SharedLogLoss"], expected)
        if "PhaseWeights" not in rules["Mouse"]:
            self.assertNotIn("MicroStepDip", rules["Mouse"])

    def test_lifecycle_does_not_treat_missing_verification_as_unchanged(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "recording.zip"
            dispatch = {"Session": "s", "LayoutId": "cycle", "Attempt": 1, "Tick": 100, "Stage": "dispatch"}
            sample = {"Session": "s", "Tick": 150, "Stage": "timing-sample",
                      "Detail": {"GapMs": 50, "Prediction": {"SharedWaitMs": 32, "WaitMs": 64}}}
            proposed = {"Session": "s", "LayoutId": "cycle", "Attempt": 1, "RequestId": "r", "Version": 18,
                        "Trigger": "automatic-workspace", "Targets": [{"Id": 1}], "Timing": {"SolveMs": 2.75},
                        "Outcome": "requested-not-yet-verified"}
            missing = {**proposed, "Outcome": "verification-overflow"}
            release = {**proposed, "RequestId": "release", "LayoutId": None, "Trigger": "automatic-gesture",
                       "GestureTiming": {"ReleaseToFirstGeometrySubmitMs": 15, "ReleaseToGestureWindowSubmitMs": None}}
            with ZipFile(path, "w") as archive:
                archive.writestr("layout-lifecycle.jsonl", "\n".join(map(json.dumps, [dispatch, sample])))
                archive.writestr("plans-1.jsonl", "\n".join(map(json.dumps, [proposed, missing, release])))
                archive.writestr("layout-coverage.json", json.dumps({"Diagnostics": {"QueueDropped": 1}}))
            report = analysis.analyze([path])
        session = report["Sessions"]["s"]
        self.assertEqual(session["Plans"]["r"]["Outcome"], "verification-overflow")
        self.assertEqual(session["LayoutCoverage"]["MissingActual"], 2)
        self.assertEqual(session["LayoutCoverage"]["DispatchedWithoutPlan"], 0)
        self.assertEqual(session["LayoutCoverage"]["TimingMs"]["SolveMs"]["P95"], 2.75)
        self.assertEqual(session["LayoutCoverage"]["TimingMs"]["ReleaseToFirstGeometrySubmitMs"]["P95"], 15)
        self.assertNotIn("ReleaseToGestureWindowSubmitMs", session["LayoutCoverage"]["TimingMs"])
        self.assertEqual(session["LayoutCoverage"]["TimingPolicyReplay"]["Shared"]["InsideWait"], 0)
        self.assertEqual(session["LayoutCoverage"]["TimingPolicyReplay"]["Personal"]["InsideWait"], 1)
        self.assertEqual(report["Archives"][0]["LayoutCoverageManifest"]["Diagnostics"]["QueueDropped"], 1)


    def test_semantic_objectives_keep_group_order_and_unknown_legacy_fields(self):
        recording = analysis.Recording()
        evidence = {"Relations": [{"First": 0, "Second": 1, "Purpose": "read-together"}],
                    "Objectives": [{"ReadableContent": 0.9}, {"ReadableContent": 0.6}]}
        for version, task in [(14, {}), (15, evidence)]:
            recording.add("plans", {"RequestId": str(version), "Version": version, "Trigger": "explicit",
                                    "Groups": [{"Ids": [31, 7], "Selected": "keep", "Task": task}]})
        groups = recording.report()["Plans"]
        self.assertIsNone(groups["14"]["CandidateGroups"][0]["Objectives"])
        group = groups["15"]["CandidateGroups"][0]
        self.assertEqual(group["Relations"], evidence["Relations"])
        self.assertEqual(dict(zip(group["Ids"], group["Objectives"]))[7], {"ReadableContent": 0.6})

    def test_solver_feedback_is_joined_once_and_orphans_remain_visible(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "recording.zip"
            group = {"Ids": [42], "Selected": "shift", "Portfolio": {"WithoutReputation": 0, "Selected": 1}}
            with ZipFile(path, "w") as archive:
                archive.writestr("layout-decisions.jsonl", json.dumps({
                    "RequestId": "abc", "Version": 16, "Session": "s", "Trigger": "explicit", "Groups": [group]}))
                archive.writestr("solver-feedback-v1.json", json.dumps([{"RequestId": "abc"}, {"RequestId": "outside"}]))
            report = analysis.analyze([path, path])
        comparison = report["Sessions"]["s"]["AlgorithmReputation"]
        self.assertEqual(comparison, {"ObservedGroups": 1, "ChangedSelections": 1, "Feedback": [{"RequestId": "abc"}]})
        self.assertEqual(report["UnlinkedSolverFeedback"], [{"RequestId": "outside"}])

    def test_axis_evidence_distinguishes_search_ranking_and_unknown(self):
        groups = [{"Ids": [120, 43], "AxisCoverage": [
            {"WindowIndex": 1, "Axis": "Width", "Generated": [900, 1040], "Feasible": [900]}]}]
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "replay.txt"
            row = {"Session": "s", "RequestId": "r", "assumeResizable": True, "CandidateGroups": groups}
            path.write_text(json.dumps(row) + "\n", encoding="utf-8")
            groups = analysis.merge_replays([path])[("s", "r", True)]["CandidateGroups"]
        reason = lambda handle, width: analysis.axis_diagnosis(groups, handle, "Width", width, 4)
        self.assertEqual(reason(43, 902), "feasible-not-selected")
        self.assertEqual(reason(43, 1042), "generated-but-rejected")
        self.assertEqual(reason(43, 1200), "axis-not-generated")
        self.assertEqual(reason(120, 900), "unknown-candidate-coverage")

    def test_interaction_identity_and_sequence_survive_overlapping_exports(self):
        recording = analysis.Recording()
        event = {"Sequence": 8, "Session": "s", "Tick": 100, "WindowId": 7, "Kind": "right-down",
                 "Identity": {"ExecutablePath": r"C:\Tools\Notes.exe", "Title": "项目 · 甲"}}
        recording.add("interactions", event)
        recording.add("interactions", {"Version": 1, "Session": "s", "Events": [event], "Dropped": 1})
        report = recording.report()
        self.assertEqual(report["Interactions"], [event])
        self.assertEqual(report["Identities"][7]["Title"], ["项目 · 甲"])
        self.assertEqual(report["DroppedDiskInteractions"], 1)

    def test_overlap_keeps_unique_focus_time_and_deduplicates_co_use(self):
        rect = {"X": -100, "Y": 0, "Width": 100, "Height": 100}
        keys = ["A" * 24, "B" * 24, "B" * 24]
        frame = {"Windows": [{"Id": i, "AppKey": key, "Rect": rect, "WorkArea": rect, "Dpi": 120,
                             "VisibleRatio": .5} for i, key in enumerate(keys, 1)]}

        def coverage(end, status="observed"):
            return {"FromTick": 10, "ToTick": end, "InitialId": 1, "Status": status,
                    "Events": [{"Tick": 12, "Id": 2}, {"Tick": 14, "Id": 1}],
                    "PointerActions": [{"Id": 1, "Count": 3}]}

        row = {"Session": "a", "Version": 7, "Tick": 20, "GeometryTick": 20, "Frame": frame,
               "FocusCoverage": coverage(20), "Windows": [{"Id": i, "VisibleRatio": .5} for i in (1,2,3)],
               "CoUse": [{"ForegroundId": 1, "VisiblePeerId": i, "ForegroundMsWithPeerVisibleAtBothEnds": 8}
                         for i in (2,3)]}
        boundary = {"Session": "a", "Version": 1, "Reason": "export", "FocusCoverage": coverage(16)}
        with tempfile.TemporaryDirectory() as tmp:
            paths = [Path(tmp) / f"{v}.zip" for v in (1,2)]
            for path in paths:
                with ZipFile(path, "w") as z:
                    z.writestr("activity-0.jsonl", json.dumps(row) + "\n" +
                               json.dumps({**row, "Tick": 30, "FocusCoverage": coverage(30, "sampling-gap"),
                                           "CoUse": None, "Frame": None}))
                    z.writestr("focus-0.jsonl", json.dumps(boundary))
            report = analysis.analyze(paths)
        session = report["Sessions"]["a"]
        self.assertEqual(report["DuplicateRowsSkipped"], 3)
        self.assertEqual(session["Coverage"]["UnknownFocusIntervals"], [[20, 30]])
        self.assertEqual(session["Coverage"]["PointerKnownMilliseconds"], 10)
        self.assertEqual(session["Coverage"]["EventForegroundMilliseconds"], 10)
        self.assertEqual(session["Apps"][keys[0]]["EventForegroundPercent"], 80)
        self.assertEqual(session["Apps"][keys[0]]["PointerActions"], 3)
        self.assertEqual(session["CoUse"][0]["Milliseconds"], 8)
        self.assertEqual(len(session["Switches"]), 2)
        self.assertEqual(session["Apps"][keys[0]]["CommonLocations"][0]["WorkAreaFraction"], [0.,0.,1.,1.])

    def test_missed_assistance_scores_only_pre_gesture_evidence_and_each_changed_dimension(self):
        from datetime import datetime, timedelta, timezone
        record = analysis.Recording()
        epoch = datetime(2026, 11, 22, tzinfo=timezone.utc)
        box = lambda x, y, width, height: dict(zip(("X", "Y", "Width", "Height"), (x, y, width, height)))
        work = box(-1000, 0, 1000, 800)
        original, manual = box(-850, 100, 400, 400), box(-900, 200, 450, 400)

        def time(tick):
            return (epoch + timedelta(milliseconds=tick)).isoformat()

        def frame(tick, geometry=original, **window):
            return {"Time": time(tick), "Truncated": False, "Displays": [{"Bounds": work, "WorkArea": work}],
                    "Windows": [{**dict(Id=2, Rect=geometry, Manageable=True, Foreground=True, WorkArea=work, Dpi=120), **window}]}

        def focus(a, b, events=()):
            return {"Status": "observed", "FromTick": a, "ToTick": b, "InitialId": 2,
                    "ObservedEndId": 2, "Events": list(events), "OmittedEvents": 0}

        def sample(tick, frm, preceding):
            record.add("activity", {"Time": time(tick), "Version": 7, "Tick": tick, "GeometryTick": tick,
                                    "FocusCoverage": preceding, "Frame": frm})

        def gesture(number, start, release, release_dpi=120):
            events = [{"GestureId": number, "WindowId": 2, "Stage": stage, "Tick": tick,
                       "Frame": geometry, "WorkArea": work, "Dpi": 120 if stage == "start" else release_dpi,
                       "AutomationMarked": False}
                      for stage, tick, geometry in (("start", start, original), ("release", release, manual))]
            record.add("gestures", {"Version": 1, "Events": events})
            record.add("adjustments", {"Version": 5, "Time": time(release), "WindowId": 2, "GestureId": number,
                       "Start": original, "End": manual, "StartWorkArea": work, "WorkArea": work, "Dpi": 120,
                       "Outcome": "stable", "StartContext": frame(start), "EndContext": frame(release, manual)})

        plan = {"Version": 9, "RequestId": "kept", "Trigger": "automatic-workspace", "Outcome": "observed-match",
                "Before": frame(1100), "Actual": frame(1700), "Targets": [], "Signals": {"Main": 2}}
        record.add("plans", plan)
        record.add("plans", {**plan, "RequestId": "later", "Before": frame(2500, manual), "Actual": frame(3000, manual)})
        sample(2000, frame(2000), focus(1000, 2000))
        sample(3000, frame(3000, manual), focus(2000, 3000))
        gesture(1, 2300, 2600)

        # Foreground continuity observes an A->B->A switch even though the endpoints are equal.
        sample(20000, frame(20000), focus(19300, 20000))
        sample(22000, frame(22000, manual), focus(20000, 22000, [{"Tick": 20800, "Id": 9}, {"Tick": 21000, "Id": 2}]))
        gesture(2, 21300, 21600)
        gesture(3, 40000, 40500)

        sample(50000, frame(50000), focus(49000, 50000))
        sample(52000, frame(52000, manual), focus(50000, 52000))
        gesture(4, 51000, 51300)

        # Another recently verified keep within the same per-axis trial should
        # not count twice, even though it has its own separate request ID.
        record.add("plans", {**plan, "RequestId": "another-keep", "Before": frame(51800), "Actual": frame(51900)})
        gesture(5, 52500, 52800)
        sample(53000, frame(53000, manual), focus(52000, 53000))

        sample(60000, frame(60000), focus(59000, 60000))
        sample(62000, frame(62000, manual), {**focus(60000, 62000), "OmittedEvents": 1})
        gesture(6, 61000, 61200)
        gesture(7, 61500, 61800, release_dpi=96)

        report = record.report()
        missed = report["MissedAssistance"]
        self.assertEqual(missed["StatusCounts"], {"no-system-placement": 1, "task-changed": 1,
                         "unknown-stale-or-absent-activity": 1, "no-recorded-request": 1,
                         "duplicate-trial-or-small-gesture": 1, "unknown-focus-gap": 1,
                         "display-changed": 1})
        self.assertEqual(missed["ScoredDimensions"], {"width": 2, "vertical-position": 2})
        first = missed["Gestures"][0]
        self.assertEqual(first["RequestId"], "kept")
        self.assertLess(first["EvidenceTick"], first["GestureStartTick"])

        def replay(target, timestamp=time(1100), signature="same"):
            return {"InputFingerprint": signature, "BeforeTime": timestamp, "Truncated": False,
                    "Trigger": "automatic-workspace", "ProjectedWindows": [{"Id": 2, "Before": original, "Rect": target}]}

        keys = ("session", "kept", False), ("session", "kept", True)
        analysis.score_missed_replays("session", report,
                    {key: replay(original) for key in keys},
                    {keys[0]: replay(manual), keys[1]: replay(manual, timestamp=time(2500))})
        self.assertEqual(first["Replay"]["fixed"]["Axes"]["width"],
                         {"Keep": .05, "Baseline": .05, "Candidate": 0, "CandidateCloserToReleaseThanKeep": True,
                          "CandidateCloserToReleaseThanBaseline": True})
        self.assertEqual(first["Replay"]["resizable"]["Status"], "unknown-replay-input")
        self.assertEqual(missed["Gestures"][3]["Replay"]["fixed"]["Status"], "unknown-no-request")
        self.assertIsNone(missed["ObservedSavedDrags"])

        probe = missed["Gestures"][3]
        self.assertEqual(probe["ProbeRequestId"], "offline-activity-50000")
        probe_key = ("session", probe["ProbeRequestId"], False)

        def probe_replay(target):
            return {**replay(target, timestamp=time(50000)), "Trigger": analysis.ACTIVITY_PROBE_TRIGGER}

        analysis.score_missed_replays("session", report, {probe_key: probe_replay(original)},
                                      {probe_key: probe_replay(manual)}, probe=True)
        self.assertEqual(probe["ProbeReplay"]["fixed"]["Status"], "paired")
        self.assertEqual(probe["Replay"]["fixed"]["Status"], "unknown-no-request")
        self.assertNotIn("ProbeReplay", first)

    def test_probe_export_preserves_preexisting_keyframes_without_gesture_data(self):
        frame = {"Time": "2026-11-22T10:03:00Z", "Truncated": False, "Displays": [{"Bounds": {"X": 0, "Y": 0, "Width": 1920, "Height": 1080},
                    "WorkArea": {"X": 0, "Y": 0, "Width": 1920, "Height": 1040}}],
                 "Windows": [{"Id": 4, "Manageable": True, "Foreground": True}]}
        activity = {"Session": "test", "Version": 7, "Tick": 100, "GeometryTick": 100, "Frame": frame}
        with tempfile.TemporaryDirectory() as tmp:
            source, output = Path(tmp) / "source.zip", Path(tmp) / "probes.zip"
            with ZipFile(source, "w") as archive:
                archive.writestr("activity-000.jsonl", json.dumps(activity))
            analysis.write_activity_probes([source, source], output)
            with ZipFile(output) as archive:
                self.assertEqual(archive.namelist(), ["layout-decisions.jsonl"])
                probe, = map(json.loads, archive.read("layout-decisions.jsonl").splitlines())
            self.assertEqual(probe["RequestId"], "offline-activity-100")
            self.assertEqual(probe["Trigger"], "offline-activity-probe")
            self.assertEqual(probe["Before"], frame)
            self.assertNotIn("Actual", probe)
            self.assertNotIn("Signals", probe)
            self.assertNotIn("Rules", probe)
            self.assertEqual(probe["Targets"], [])

    def test_surfaces_keep_host_geometry_and_release_timing(self):
        record = analysis.Recording()
        child = {"X": 50, "Y": 100, "Width": 50, "Height": 100}
        host = {"X": 0, "Y": 0, "Width": 200, "Height": 200}
        row = {"Version": 1, "Session": "a", "WindowId": 2, "HostId": 1, "ChildRect": child,
               "HostRect": host, "ChildApp": "A" * 24, "HostApp": "B" * 24, "Rule": "peek"}
        record.add("surfaces", {**row, "Tick": 4, "Action": "suppress"})
        record.add("surfaces", {**row, "Tick": 504, "Action": "release"})
        result = record.report()
        self.assertEqual(result["SurfaceActions"], {"suppress": 1, "release": 1})
        self.assertEqual(result["SurfaceEvents"][0]["ChildToHostAreaRatio"], .125)
        self.assertEqual(result["SurfaceEvents"][1]["MillisecondsSinceObservedSuppression"], 500)
        self.assertEqual(result["Identities"][1]["Identity"], "B" * 24)

    def test_compare_separates_sessions_and_uses_original_exposure_loss(self):
        with tempfile.TemporaryDirectory() as tmp:
            baseline, candidate = (Path(tmp) / name for name in ("baseline.txt", "candidate.txt"))
            rows = [{"Session": session, "RequestId": "shared", "assumeResizable": resize,
                     "InputFingerprint": "shared-input", "Truncated": False,
                     "PostArrangeRegret": .2, "ProtectedRegionsPreserved": True, "Moves": [],
                     "SceneEffects": [{"Rule": "keep", "SubjectId": 2, "BeforeVisible": .6, "AfterVisible": .6,
                                       "LostVisible": .01, "MaxLoss": .05}]}
                    for session in ("a","b") for resize in (True,False)]
            baseline.write_text("PASS normal replay header\n" + "\n".join(map(json.dumps, rows)), encoding="utf-8")
            rows[1] = {**rows[1], "HorizontalReleaseDistance": .3}
            rows[0] = {**rows[0], "HorizontalReleaseDistance": .1, "ProtectedRegionsPreserved": False,
                       "SceneEffects": [{**rows[0]["SceneEffects"][0], "AfterVisible": .7, "LostVisible": .06}]}
            candidate.write_text("\n".join(map(json.dumps, rows)), encoding="utf-8")
            report = analysis.compare(baseline, candidate)
            self.assertTrue(report["CompletePairing"])
            request = report["Sessions"]["a"]["Assumptions"]["resizable"]["Requests"][0]
            self.assertEqual(request["Harm"], ["protected-region-regression"])
            self.assertEqual(request["HorizontalReleaseDistanceDelta"], -.1)
            farther = report["Sessions"]["a"]["Assumptions"]["fixed"]
            self.assertEqual(farther["Requests"][0]["Harm"], [])
            self.assertEqual(farther["Summary"]["HorizontalReleaseDistanceDelta"]["Farther"], 1)
            historical = report["Sessions"]["a"]["ObservedOnRecordedDesktop"]
            self.assertEqual(historical["PairedRequests"], 1)
            self.assertIsNone(historical["LinkedManualFollowups"])
            self.assertTrue(request["ReferenceVisibilityLosses"][0]["LossLimitExceeded"])
            self.assertEqual(request["ReferenceVisibilityLosses"][0]["AdditionalLossOfOriginalExposure"], .05)
            candidate.write_text("\n".join(map(json.dumps, rows[1:])), encoding="utf-8")
            self.assertFalse(analysis.compare(baseline, candidate)["CompletePairing"])

    def test_distance_and_protection_need_comparable_inputs(self):
        with tempfile.TemporaryDirectory() as tmp:
            paths = [Path(tmp) / name for name in ("base", "trial")]
            for side, path in enumerate(paths):
                rows = [{"RequestId": request, "Session": "test", "assumeResizable": assume,
                         "InputFingerprint": None if request == "missing" else str(side),
                         "Truncated": False, "HorizontalReleaseDistance": side,
                         "ProtectedRegionsPreserved": side == 0}
                        for request in ("different", "missing") for assume in (False, True)]
                path.write_text("\n".join(map(json.dumps, rows)), encoding="utf-8")
            result = analysis.compare(*paths)
            view = result["Sessions"]["test"]["Assumptions"]["resizable"]
            self.assertFalse(result["CompletePairing"])
            self.assertEqual(view["Summary"]["Pairing"], {"input-mismatch": 1, "unknown-replay-input": 1})
            for request in view["Requests"]:
                self.assertEqual(request["Harm"], [])
                self.assertIsNone(request["HorizontalReleaseDistanceDelta"])

    def test_reference_evaluation_counts_only_same_subject_and_observation(self):
        def effect(subject, lost, before=.6, rule="eval"):
            return {"Rule": rule, "SubjectId": subject, "BeforeVisible": before,
                    "AfterVisible": .8, "LostVisible": lost, "MaxLoss": .025}

        pairs = {
            "many": ([effect(1, .1), effect(2, 0)], [effect(1, .02), effect(2, 0)]),
            "saved": ([effect(2, .2)], [effect(2, 0)]),
            "changed": ([effect(1, .7)], [effect(9, .1)]),
            "null": ([effect(1, None)], [effect(1, .2)]),
            "truncated": ([effect(1, .9)], [effect(1, .05)]),
            "basis": ([effect(1, .3)], [effect(1, .05, before=.5)]),
            "absent": (None, [effect(1, .12)]),
        }
        with tempfile.TemporaryDirectory() as tmp:
            traces = [Path(tmp) / f"{name}.txt" for name in ("baseline", "candidate")]
            for side, path in enumerate(traces):
                rows = [{"Session": "capture", "RequestId": request, "assumeResizable": assume,
                         "InputFingerprint": "input-" + request, "Truncated": request == "truncated", "EvaluationEffects": effects[side]}
                        for request, effects in pairs.items() for assume in (True, False)]
                path.write_text("\n".join(map(json.dumps, rows)), encoding="utf-8")
            result = analysis.compare(*traces)
        self.assertTrue(result["CompletePairing"])
        summary = result["ReferenceEvaluationByAssumption"]["resizable"]
        self.assertEqual(summary["JointlyObservableRequests"], 2)
        self.assertEqual(summary["JointlyObservableSubjects"], 3)
        self.assertEqual(summary["Baseline"]["PercentOfJointlyObservableRequestsWithLoss"], 100)
        self.assertEqual(summary["Baseline"]["SumLostVisible"], .3)
        self.assertEqual(summary["Candidate"]["PercentOfJointlyObservableRequestsWithLoss"], 50)
        self.assertEqual(summary["Candidate"]["SumLostVisible"], .02)
        self.assertEqual(summary["RequestCoverage"], {"jointly-observable": 2, "no-joint-subjects": 3,
                                                       "evaluation-missing": 1, "truncated": 1})
        self.assertEqual(summary["ExcludedSubjects"], {"different-observation-basis": 1,
                                                       "missing-or-changed-subject": 2, "null-measurement": 1})
        local = result["Sessions"]["capture"]["Assumptions"]["resizable"]["Summary"]["ReferenceEvaluation"]
        self.assertEqual(local["ByRuleAndSubject"][1]["JointlyObservableRequests"], 2)
        empty = analysis.summarize_reference_evaluation([])
        self.assertEqual(empty["JointlyObservableSubjects"], 0)
        self.assertIsNone(empty["Candidate"]["SumLostVisible"])
        self.assertIsNone(empty["Candidate"]["PercentOfJointlyObservableRequestsWithLoss"])


if __name__ == "__main__":
    unittest.main()
