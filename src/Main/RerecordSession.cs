using System.Runtime.Versioning;
using LinkEts2Nav.Diagnostics;
using LinkEts2Nav.Input;
using LinkEts2Nav.Map;
using LinkEts2Nav.Replay;

namespace LinkEts2Nav;

internal sealed class RerecordSession(string sourcePath, string outputPath)
{
    internal const long RecordingBudgetBytes = 1_000_000_000L;
    internal string OutputPath { get; } = outputPath;
    internal bool CreatedOutput { get; private set; }
    internal long? CompletedFrame { get; private set; }

    [SupportedOSPlatform("windows")]
    internal void Start(NavigationSession session, DiagnosticLog diagnostics, Action requestExit)
    {
        var source = new RerecordInput(ReplayReader.Read(sourcePath).GetEnumerator(), session.IsStopping);
        session.OnStop(source.Dispose);
        if (!source.ReadInitialKeyframe() || session.IsStopping()) return;

        Directory.CreateDirectory(Path.GetDirectoryName(OutputPath)!);
        var recorder = ReplayRecorder.StartFullSession(OutputPath, RecordingBudgetBytes, session.Id,
            session.CurrentFrame, diagnostics);
        CreatedOutput = true;
        session.OnStop(() =>
        {
            try { recorder.Stop(); }
            catch (Exception error)
            {
                NavigationSession.AddFrameContext(error, session.CurrentFrame(), "Replay");
                throw;
            }
        });

        var input = GameInputSession.StartReplay(session.OnStop, recorder, diagnostics);
        var state = (IReplayState)input;
        state.RestoreReplayKeyframe(state.CaptureKeyframe());
        var gdm = GameDataManager.Start(session.Stopping, error =>
        {
            NavigationSession.AddFrameContext(error, session.CurrentFrame(), GameDataManager.ModuleName);
            session.ReportException(error);
        }, session.OnStop, recorder, diagnostics, input);
        Program.StartRecordingGameLoop(session, recorder, input, gdm,
            (() => source.PrepareFrame(session.CurrentFrame() + 1, input), Finish));

        void Finish(bool restart)
        {
            var frame = session.CurrentFrame();
            if (restart) source.CheckRestart(frame);
            if (session.IsStopping()) return;
            CompletedFrame = frame;
            requestExit();
        }
    }
}
