using InstantTeleprompter;

int count = 0;
void Check(bool condition, string scenario)
{
    if (!condition) throw new InvalidOperationException(scenario);
    Console.WriteLine($"PASS {scenario}");
    count++;
}

string root = Path.Combine(Path.GetTempPath(), "instant-teleprompter-win-tests-" + Guid.NewGuid().ToString("N"));
try
{
    string file = Path.Combine(root, "Session.json");
    var session = new Session(file);
    Check(session.Data.Appearance.Reference == .5 && !session.Playing, "Starts paused with centered guide");
    session.Toggle();
    Check(!session.Playing, "Empty document does not start");
    session.SetText("第一句🙂。\r\n第二句。\n第三句！");
    Check(session.Passages.Count == 3 && !session.Data.Text.Contains('\r'), "Chinese sentence boundaries and newline normalization");
    Check(session.CharacterCount == 13 && session.Data.Anchor == 0, "First paste begins at the first sentence");
    session.Locate(4, takeOver: false);
    Check(session.Data.Anchor == 3, "Surrogate pair is kept intact");
    session.Step(1);
    int original = session.Data.Anchor;
    session.SetText("开头。" + session.Data.Text);
    Check(session.Data.Anchor == original + 3 && session.CurrentPassage == 2, "Insertion before active text preserves the passage");
    session.Data.Automatic = true;
    session.Toggle();
    session.Locate(original + 6, takeOver: true);
    Check(!session.Playing && session.CurrentPassage == 2, "Manual seek pauses automatic playback");
    session.Toggle();
    Check(session.Playing && session.CurrentPassage == 2, "Continue keeps the latest anchor");
    session.Step(1);
    Check(!session.Playing && session.CurrentPassage == 3, "Stepping moves to the next sentence and pauses");
    session.Locate(int.MaxValue, takeOver: false);
    Check(session.Data.Anchor == session.Data.Text.Length - 1, "Position clamps at end");
    session.Locate(-5, takeOver: false);
    Check(session.Data.Anchor == 0, "Position clamps at start");
    session.Data.Appearance.MirrorX = true;
    session.Data.Appearance.FontSize = 78;
    session.Data.Prompt = new Placement(-1920, 30, 700, 550);
    Check(session.Save(), "Write session atomically");
    var restored = new Session(file);
    Check(restored.Data.Text == session.Data.Text && restored.Data.Appearance.FontSize == 78 &&
          restored.Data.Appearance.MirrorX && restored.Data.Prompt == session.Data.Prompt && !restored.Playing, "Restore saved document, style and second-screen geometry");
    File.WriteAllText(file, "{broken JSON");
    var corrupt = new Session(file);
    Check(corrupt.SaveError.Length > 0 && File.ReadAllText(file) == "{broken JSON", "Invalid session is preserved on load");
    corrupt.SetText("新稿。");
    Check(corrupt.Save() && Directory.EnumerateFiles(root, "*.unreadable-*").Any(), "Preserve unreadable backup before replacing it");
    var mixed = "🎬 现在开始拍摄。This camera is ready. 我哋而家正式开始录影。";
    var mixedMatch = new SpeechMatch(mixed, SpeechLanguage.Auto, Sensitivity.Balanced)
        .Match("现在开始拍摄 this camera is ready 我哋而家正式开始录影", 0, true);
    Check(mixedMatch is { Finished: true } && mixed[mixedMatch.Value.Offset] == '影', "Trilingual alignment preserves original UTF-16 offsets");
    var cantonese = new SpeechMatch("我们现在可以继续拍摄下一幕。", SpeechLanguage.Cantonese, Sensitivity.Balanced);
    Check(cantonese.Match("我哋而家可以继续拍摄下一幕", 0, true) is { Finished: true },
        "Cantonese alternatives locate spoken phrasing");
    var english = new SpeechMatch("The camera is ready and recording our next scene.", SpeechLanguage.English, Sensitivity.Balanced);
    Check(english.Match("the camera is ready and recording our next scene", 0, true) is { Finished: true },
        "English word evidence reaches the correct position");
    Check(english.Match("这个句子完全和英语文稿无关", 0, true) == null, "English selection rejects non-English speech");
    var repeated = "现在开始正式拍摄。我们调整灯光和机位，确定采访现场的设备都可以正常运行。现在开始正式拍摄。";
    var duplicates = new SpeechMatch(repeated, SpeechLanguage.Auto, Sensitivity.Balanced);
    Check(duplicates.Match("现在开始正式拍摄", 0, true) is { Offset: < 9 }, "Repeated text does not pull the anchor to a distant paragraph");
    var offScript = new SpeechMatch("现在开始拍摄新一幕。请确认灯光和摄像机位置。", SpeechLanguage.Auto, Sensitivity.Balanced);
    Check(offScript.Match("明天乘坐火车去旅行", 0, true) == null, "Off-script recognition does not advance");
    restored.Data.Speech = true;
    restored.Data.Automatic = false;
    restored.Toggle();
    restored.Locate(3, takeOver: true);
    Check(!restored.Playing, "Manual seek pauses speech following");
    var state = restored.Data.Video;
    state.Mode = OutputMode.Split;
    state.Share = .61;
    state.Rotation = 1;
    restored.Data.Language = SpeechLanguage.Cantonese;
    Check(restored.Save(), "Persist speech and video preferences");
    var saved = new Session(file);
    Check(saved.Data.Speech && saved.Data.Language == SpeechLanguage.Cantonese &&
          saved.Data.Video.Mode == OutputMode.Split && saved.Data.Video.Share == .61 &&
          saved.Data.Video.Rotation == 1 && !saved.Playing, "Restore Windows V0.4 settings without starting capture");
    Console.WriteLine($"{count} checks passed");
}
finally
{
    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
}
