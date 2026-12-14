using System;
using System.IO;
using System.Text;

namespace XingShu.Advisor.Protocol
{
    /// <summary>
    /// Optional local privacy-safe decision-frame recorder (JSONL).
    /// Disabled by default; stores zero PII (no UIDs, player names, or room IDs).
    /// Output files can be ingested directly by Phase 2 ml/advisor_ml/extract_rep_dataset.py.
    /// </summary>
    public sealed class DecisionRecorder
    {
        private const long MaxFileBytes = 32L * 1024L * 1024L;
        private readonly object _sync = new object();
        private string _outputPath;
        private string _lastSignature = "";
        private int _recordedCount;

        public bool Enabled { get; set; }
        public int RecordedCount => _recordedCount;
        public string OutputPath => _outputPath;

        public DecisionRecorder(string baseDirectory)
        {
            string dir = string.IsNullOrEmpty(baseDirectory)
                ? Path.Combine(Path.GetTempPath(), "XingShuAdvisor")
                : Path.Combine(baseDirectory, "advisor_data");
            _outputPath = Path.Combine(dir, "decision_frames.jsonl");
        }

        public void SetOutputPath(string path)
        {
            if (!string.IsNullOrEmpty(path))
            {
                lock (_sync)
                {
                    _outputPath = path;
                }
            }
        }

        public bool RecordIfNew(DecisionFrame frame, AdvisorResult rec)
        {
            if (!Enabled || frame == null || frame.Kind == DecisionKind.None) return false;
            string sig = frame.Signature ?? "";
            lock (_sync)
            {
                if (!string.IsNullOrEmpty(sig) && string.Equals(sig, _lastSignature, StringComparison.Ordinal))
                {
                    return false;
                }
                try
                {
                    string dir = Path.GetDirectoryName(_outputPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    if (File.Exists(_outputPath))
                    {
                        var fi = new FileInfo(_outputPath);
                        if (fi.Length >= MaxFileBytes)
                        {
                            string rotated = _outputPath + ".prev";
                            if (File.Exists(rotated)) File.Delete(rotated);
                            File.Move(_outputPath, rotated);
                        }
                    }
                    string line = AdvisorJsonCodec.SerializeRecordedLine(frame, rec);
                    File.AppendAllText(_outputPath, line + "\n", Encoding.UTF8);
                    _lastSignature = sig;
                    _recordedCount++;
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }
    }
}
