using System.Windows;

namespace MotionVision;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool testPylon = e.Args.Contains("--self-test-pylon");
        bool testPlc = e.Args.Contains("--self-test-plc");
        bool testTrigger = e.Args.Contains("--self-test-trigger");
        bool testPipeline = e.Args.Contains("--self-test-pipeline");
        bool testLot = e.Args.Contains("--self-test-lot");
        if (testPlc || testPylon || testTrigger || testPipeline || testLot || e.Args.Contains("--self-test"))
        {
            try
            {
                if (testPlc) Verification.RunPlc();
                else if (testPylon) Verification.RunPylon();
                else if (testTrigger) Verification.RunHardwareTrigger();
                else if (testPipeline) Verification.RunPipeline();
                else if (testLot) Verification.RunLotAndTraceability();
                else Verification.Run();
                Shutdown(0);
            }
            catch (Exception error) { System.IO.File.WriteAllText("verification-error.txt", error.ToString()); Shutdown(1); }
            return;
        }
        new MainWindow().Show();
    }
}
