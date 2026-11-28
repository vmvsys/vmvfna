using System.Text;

namespace FieldNetworkAssistant.App.Diagnostics;

/// <summary>Plain text PASS/FAIL report written as the checks run, so a hang or crash still leaves evidence.</summary>
public sealed class VerificationReport
{
    private readonly string _path;

    public VerificationReport(string path)
    {
        _path = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Empty, Encoding.UTF8);
    }

    public int Failures { get; private set; }

    public int Passes { get; private set; }

    public void Line(string text) => File.AppendAllText(_path, text + Environment.NewLine, Encoding.UTF8);

    public bool Check(string name, bool passed, string detail = "")
    {
        if (passed)
        {
            Passes++;
        }
        else
        {
            Failures++;
        }

        Line($"{(passed ? "PASS" : "FAIL")}  {name}{(detail.Length > 0 ? $"  [{detail}]" : string.Empty)}");
        return passed;
    }

    public int Finish()
    {
        Line(string.Empty);
        Line($"RESULT: {Passes} passed, {Failures} failed");
        return Failures == 0 ? 0 : 1;
    }
}
