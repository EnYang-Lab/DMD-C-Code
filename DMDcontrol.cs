// BehaveAndScanSPIM assay uses a persistent 64-bit Python SDK worker.
// Entry point for assay authors: DMDControl.DMD.
// Reference System.Runtime.Serialization and NationalInstruments.DAQmx for the host architecture.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;
using DaqTask = NationalInstruments.DAQmx.Task;
using DaqDigitalWriter = NationalInstruments.DAQmx.DigitalSingleChannelWriter;
using DaqDigitalReader = NationalInstruments.DAQmx.DigitalSingleChannelReader;
using DaqChannelGrouping = NationalInstruments.DAQmx.ChannelLineGrouping;


namespace DMDControl
{
    /// <summary>One session per acquisition controller. Call from the acquisition thread.</summary>
    public sealed class DMD : IDisposable
    {
        // Only the Python worker may own USB and schedule exposures in this assay.
        public bool PythonEvaluation { get; private set; }
        private DrawerClient drawer;
        private Func<long> acquiredSamples;
        private long firstSaved = -1, nextClock;
        private string evaluationResult = "waiting";

        private sealed class DrawerClient
        {
            private readonly System.Diagnostics.Process child = new System.Diagnostics.Process();
            private readonly ManualResetEvent ready = new ManualResetEvent(false);
            private volatile string failure, result;
            private volatile bool initialized;
            private bool launched, stopped;

            public DrawerClient(string shared, string path, string sdk, int baseline, int rate)
            {
                string python = Environment.GetEnvironmentVariable("DMD_PYTHON");
                if (String.IsNullOrWhiteSpace(python)) python = @"C:\ProgramData\miniconda3\envs\dmd\python.exe";
                string root = AppDomain.CurrentDomain.BaseDirectory;
                string script = new[] { @"..\..\StimAndSwim\dmd_drawer.py",
                    @"..\..\..\StimAndSwim\dmd_drawer.py", "dmd_drawer.py" }
                    .Select(x => Path.GetFullPath(Path.Combine(root,x))).FirstOrDefault(File.Exists);
                if (script == null || !File.Exists(python))
                    throw new FileNotFoundException("Check DMD_PYTHON and dmd_drawer.py in StimAndSwim or beside the EXE.");
                child.StartInfo = new System.Diagnostics.ProcessStartInfo(python,
                    "-I -u " + Quote(script) + " " + Quote(Path.GetFullPath(shared)) + " " +
                    Quote(path+".dmd") + " " + Quote(sdk) + " " + baseline + " " + rate)
                {
                    UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true,
                    RedirectStandardOutput=true, RedirectStandardError=true
                };
                child.OutputDataReceived += (s,e) => {
                    string msg=e.Data;
                    if (msg == null) { ready.Set(); return; }
                    if (msg == "DRAWER READY") { initialized=true; ready.Set(); }
                    else if (msg.StartsWith("DRAWER ERROR ")) { failure=msg; ready.Set(); }
                    else if (msg.StartsWith("DRAWER DONE ")) result=msg;
                };
                child.ErrorDataReceived += (s,e) => {
                    if (e.Data == null) return;
                    try { File.AppendAllText(path+".dmd.worker.txt",e.Data+Environment.NewLine); }
                    catch (IOException) { Console.Error.WriteLine(e.Data); }
                };
                try
                {
                    child.Start();
                    launched = true;
                    child.BeginOutputReadLine();
                    child.BeginErrorReadLine();
                    if (!ready.WaitOne(180000)) throw new TimeoutException("Drawer USB startup exceeded 180 s.");
                    Check();
                    if (!initialized) throw new IOException("Python closed without READY. See .dmd.worker.txt.");
                }
                catch
                {
                    if (launched) { try { child.StandardInput.Close(); } catch { } }
                    child.Dispose();
                    throw;
                }
            }

            private static string Quote(string s)
            {
                if (s.Contains("\"")) throw new ArgumentException("Invalid path");
                return "\"" + s + (s.EndsWith("\\") ? "\\" : "") + "\"";
            }

            public void Check()
            {
                if (failure != null) throw new IOException(failure);
                if (child.HasExited) throw new IOException("Drawer worker exited early. See the .dmd.worker.txt log.");
            }

            public void Clock(long origin,long first,long rows,long sample,long stamp)
            {
                Check();
                child.StandardInput.WriteLine("CLOCK {0} {1} {2} {3} {4} {5}",origin,first,rows,sample,stamp,
                    System.Diagnostics.Stopwatch.Frequency);
                child.StandardInput.Flush();
            }

            public string Finish(long rows,out int count,out long first)
            {
                if (stopped) throw new InvalidOperationException("Drawer already closed.");
                stopped=true;
                try
                {
                    try
                    {
                        if (!child.HasExited) child.StandardInput.WriteLine("STOP " + rows);
                    }
                    catch (IOException) { }
                    finally { try { child.StandardInput.Close(); } catch (IOException) { } }
                    if (!child.WaitForExit(90000))
                        throw new TimeoutException("Drawer cleanup timed out. Optical state unconfirmed.");
                    child.WaitForExit();
                    if (failure != null || result == null || child.ExitCode != 0)
                        throw new IOException(failure ?? "No completion from Drawer. Check .dmd.worker.txt.");
                    var fields=result.Split(' ');
                    count=Int32.Parse(fields[2]);
                    first=Int64.Parse(fields[3]);
                    return fields[4];
                }
                finally { child.Dispose(); }
            }
        }

        public enum DmdControlMode { Bnc, Usb }
        public DmdControlMode Mode { get; set; } = DmdControlMode.Bnc;
        public string SharedFolder { get; set; } = @"S:\DMD COMMOM";
        public string SdkPath { get; set; } = @"C:\Program Files\Mightex\PolyScan\MT_Polygon1000_SDK.dll";
        public bool Enabled { get; private set; }
        public bool HandlesErrors { get { return Enabled || assays.Contains(currentMode); } }
        private string Stage { get; set; }
        // Save continuously through baseline. Only stimulus requests wait.
        public int BaselineMs { get; set; } = 30000;
        private int baselineMs;
        private long origin = -1, blockStartSample, firstOnSample = -1;
        private long periodicDue, trainDue;
        private int periodicEvent, trainEvent;
        private long BaselineSamples { get { return ((long)baselineMs * sampleRate + 999) / 1000; } }
        private bool RecordingReady { get { return Enabled && aiStarted && dmdFilesReady &&
            (!waitForCamera || ttlSeen) && (PythonEvaluation ? drawer != null : dmd != null) && !closed; } }

        public bool Ready { get { return RecordingReady && origin >= 0 &&
            samplesRead >= origin + BaselineSamples; } }

        private readonly HashSet<int> assays = new HashSet<int> { 20261214 };
        private bool started, closed, pendingBlock, feedbackStarted;
        private int sampleRate, currentMode, elapsedMs;
        private string folder, savedPath;
        private long savedRows;
        private int savedPulses;
        private Action<string> notify;

        public void RegisterAssay(int mode)
        {
            if (started) throw new InvalidOperationException("Register DMD assays before acquisition.");
            assays.Add(mode);
        }

        public void Begin(int mode, bool triggered, int rate, string saveFolder, Action<string> onError = null)
        {
            if (started || closed) throw new InvalidOperationException("Use a new DMD instance per run.");
            started = true;
            startMode = currentMode = mode;
            Enabled = assays.Contains(mode);
            waitForCamera = triggered;
            sampleRate = rate;
            folder = saveFolder;
            notify = onError;
            runMode = Mode;
            Stage = "preparing assay";
            WriteLocator(Enabled ? "DMD setup started" : "DMD logging disabled for this clmode");
            if (!Enabled) return;
            if (String.IsNullOrWhiteSpace(folder))
                throw new InvalidOperationException("Select a behavior save folder before starting a DMD assay.");
            if (BaselineMs < 0) throw new ArgumentOutOfRangeException("BaselineMs");
            baselineMs = BaselineMs;
            if (rate <= 0) throw new ArgumentOutOfRangeException("rate");
            if (runMode != DmdControlMode.Bnc && runMode != DmdControlMode.Usb)
                throw new ArgumentOutOfRangeException("Mode");
            PythonEvaluation = mode == 20261214 && !UseTestTrains;
            if (PythonEvaluation) { runMode = DmdControlMode.Usb; return; }
            OpenDmd();
        }

        public bool FilesExist(string path)
        {
            return File.Exists(path + ".dmd.evaluation.json") || File.Exists(path + ".dmd.bin") || File.Exists(path + ".dmd.csv") ||
                File.Exists(path + ".dmd.rois.json") || File.Exists(path + ".dmd.order.csv") ||
                File.Exists(path + ".dmd.trains.csv") || File.Exists(path + ".dmd.status.txt");
        }

        public void OpenRecording(string path, Func<long> acquired)
        {
            if (!Enabled) return;
            if (PythonEvaluation)
            {
                if (closed || drawer != null || acquired == null) throw new InvalidOperationException("Invalid Drawer setup.");
                Stage = "initializing Python Drawer USB";
                acquiredSamples = acquired;
                drawer = new DrawerClient(SharedFolder,path,SdkPath,baselineMs,sampleRate);
                savedPath = path;
                controllerReady = dmdFilesReady = true;
                Stage = "starting NI acquisition";
                return;
            }
            if (closed || dmd == null || dmdRecording != null || acquired == null)
                throw new InvalidOperationException("Open the DMD recording once after successful setup.");
            Stage = "creating DMD recording files";
            dmdRecording = new DmdRecording(runMode, sampleRate, acquired);
            SaveRunSnapshot(path);
            savedPath = path;
            dmdFilesReady = true;
            Stage = "configuring NI acquisition";
            WriteLocator((waitForCamera ? "Armed for camera TTL" : "Automatic recording") +
                Environment.NewLine + path + ".dmd.bin" + Environment.NewLine + path + ".dmd.csv");
        }

        public void StartFeedback()
        {
            if (!Enabled) return;
            if (!dmdFilesReady || feedbackStarted || aiStarted)
                throw new InvalidOperationException("Start feedback once before the analog clock.");
            Stage = "starting DMD feedback";
            if (!PythonEvaluation) dmdRecording.StartFeedback(DmdFeedback, DmdClock);
            feedbackStarted = true;
            Stage = "starting NI analog acquisition";
        }

        public void AcquisitionStarted()
        {
            if (Enabled && (!feedbackStarted || closed))
                throw new InvalidOperationException("DMD feedback was not armed.");
            aiStarted = true;
            if (PythonEvaluation) WriteLocator("Drawer USB ready, NI started. " +
                (waitForCamera ? "Waiting for camera TTL." : "Manual recording.") + Environment.NewLine + savedPath);
            if (Enabled && !waitForCamera) origin = 0;
            Stage = "running acquisition";
        }

        public void ReadBlock(int count)
        {
            if (Enabled)
            {
                if (closed || !aiStarted || count <= 0 || pendingBlock)
                    throw new InvalidOperationException("Invalid or unsaved DMD acquisition block.");
                Stage = "reading DMD feedback";
                blockStartSample = samplesRead;
                if (PythonEvaluation) drawer.Check(); else dmdRecording.Read(count);
                pendingBlock = true;
                Stage = "processing acquisition block";
            }
            samplesRead += count;
        }

        public void CameraStarted(int offsetInBlock = 0)
        {
            if (ttlSeen) return;
            if (Enabled && waitForCamera)
            {
                if (!pendingBlock || offsetInBlock < 0 || blockStartSample + offsetInBlock >= samplesRead)
                    throw new ArgumentOutOfRangeException("offsetInBlock");
                origin = blockStartSample + offsetInBlock;
            }
            ttlSeen = true;
        }

        // Called once after the host has checked both camera channels.
        public bool ShouldSave(bool manualWrite)
        {
            if (!Enabled) return manualWrite;
            if (!pendingBlock) throw new InvalidOperationException("Read a block before checking the save gate.");
            if (!waitForCamera || ttlSeen) return true;
            pendingBlock = false; // Pre-trigger samples still count on the AI clock.
            return false;
        }

        public void SaveBlock()
        {
            if (!Enabled) return;
            if (!pendingBlock || !RecordingReady) throw new InvalidOperationException("No matching DMD block to save.");
            Stage = "writing DMD samples";
            if (PythonEvaluation)
            {
                if (firstSaved < 0) firstSaved = blockStartSample;
                if (blockStartSample != firstSaved + savedRows) throw new IOException("Gap in saved AI blocks.");
                savedRows += samplesRead - blockStartSample;
                pendingBlock = false;
                if (samplesRead >= nextClock)
                {
                    long before=System.Diagnostics.Stopwatch.GetTimestamp();
                    long sample=acquiredSamples();
                    long after=System.Diagnostics.Stopwatch.GetTimestamp();
                    drawer.Clock(origin,firstSaved,savedRows,sample,before+(after-before)/2);
                    nextClock=samplesRead+sampleRate/10;
                }
                Stage = "Python Drawer evaluation";
                return;
            }
            try { dmdRecording.Save(); }
            catch (Exception error)
            {
                if (TrainActive)
                {
                    try { FinishTrain("failed"); }
                    catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                }
                throw;
            }
            pendingBlock = false;
            Stage = "processing acquisition block";
        }

        public void Tick(int mode, int timeMs)
        {
            currentMode = mode;
            // The display stopwatch may be reset by the camera or UI.
            elapsedMs = Enabled && Ready ? (int)Math.Min(int.MaxValue,
                (samplesRead - origin - BaselineSamples) * 1000L / sampleRate) : -1;
            if (mode != startMode && (Enabled || assays.Contains(mode)))
            {
                Off();
                throw new InvalidOperationException("DMD assay changed. Stop and restart with the new mode.");
            }
            if (PythonEvaluation) return;
            if (TrainActive && dmdRecording.Train.Complete)
            {
                if (!dmd.TrainDone) throw new IOException("NI trigger waveform failed to finish on the AI clock.");
                FinishTrain("complete");
            }
            if (!Ready || (dmdPulse != null && dmdPulse.IsCompleted)) Off();
        }

        private int lastTrainEvent = -1;
        public bool UseTestTrains { get; set; } = false;
        public bool TrainActive { get { return dmdRecording != null && dmdRecording.Train != null; } }

        // Call once or repeatedly with the same eventId. Change eventId for a new train.
        public void PulseTrain(string roiId, int frequencyHz, int pulseWidthMs, int durationMs, int eventId = 0)
        {
            if (!Enabled || closed || runMode != DmdControlMode.Bnc)
                throw new InvalidOperationException("PulseTrain requires a registered BNC assay.");
            if (eventId < 0) throw new ArgumentOutOfRangeException("eventId");
            if (!Ready || eventId == lastTrainEvent) return;
            if (TrainActive || dmdPulse != null || pendingBlock)
                throw new InvalidOperationException("Call after SaveBlock. Allow the previous stimulus to finish.");
            string id = roiId ?? dmdOrder[dmdNext];
            var train = new HardwareTrain(id, eventId, sampleRate, frequencyHz, pulseWidthMs, durationMs);
            Stage = "preparing hardware train " + id;
            dmdRecording.BeginTrain(train, savedPath);
            try
            {
                dmd.StartTrain(train, dmdRecording.Now);
                dmdRecording.LogTrain("started");
                pulseCommands++;
            }
            catch (Exception error)
            {
                try { FinishTrain("failed"); }
                catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                throw;
            }
            lastTrainEvent = eventId;
            if (roiId == null) dmdNext = (dmdNext + 1) % dmdOrder.Length;
            Stage = "checking P0.2 train feedback";
        }

        public void EveryTrain(int periodMs, int frequencyHz, int pulseWidthMs, int durationMs, string roiId = null)
        {
            if (periodMs <= durationMs || durationMs <= 0)
                throw new ArgumentException("Allow a gap between trains.");
            if (!Ready || pendingBlock || TrainActive || dmdPulse != null || samplesRead < trainDue) return;
            if (trainEvent == lastTrainEvent) ++trainEvent;
            PulseTrain(roiId, frequencyHz, pulseWidthMs, durationMs, trainEvent++);
            trainDue = NextDue(periodMs);
        }

        private void FinishTrain(string reason)
        {
            try { dmd.Blank(); }
            catch { dmdRecording.EndTrain("blank_failed"); throw; }
            dmdRecording.EndTrain(reason);
        }

        public void Every(int periodMs, int onMs, string roiId = null)
        {
            if (periodMs <= 0 || onMs <= 0 || onMs > periodMs)
                throw new ArgumentException("DMD requires 0 < onMs <= periodMs.");
            if (!Ready || pendingBlock || TrainActive || dmdPulse != null || samplesRead < periodicDue) return;
            if (periodicEvent == dmdLastWindow) ++periodicEvent;
            // Never shorten a late pulse, replay missed slots, or blank it on a later tick.
            PulseOnce(periodicEvent++, onMs, roiId);
            periodicDue = NextDue(periodMs);
        }

        private long NextDue(int periodMs)
        {
            // Include arming latency and avoid catch-up bursts if the AI reader falls behind.
            return Math.Max(samplesRead, dmdRecording.Now()) + ((long)periodMs * sampleRate + 999) / 1000;
        }

        // Give each successive event a distinct ID. Omit roiId to follow the saved shuffle.
        public void PulseOnce(int eventId, int durationMs, string roiId = null)
        {
            if (!Enabled || closed) throw new InvalidOperationException("Start a registered DMD assay first.");
            if (PythonEvaluation) throw new InvalidOperationException("Python owns this assay's pulse schedule.");
            if (TrainActive) throw new InvalidOperationException("Stop the train before a single pulse.");
            if (!Ready || durationMs <= 0) { Off(); return; }
            if (eventId < 0) throw new ArgumentOutOfRangeException("eventId");
            if (eventId == dmdLastWindow) return;
            EndDmdPulse();
            string id = roiId ?? dmdOrder[dmdNext];
            Stage = "issuing ROI pulse " + id;
            dmdPulse = dmd.PulseRoiAsync(id, durationMs);
            pulseCommands++;
            Stage = "running assay";
            dmdLastWindow = eventId;
            if (roiId == null) dmdNext = (dmdNext + 1) % dmdOrder.Length;
            Console.WriteLine("DMD | {0} ms | ROI {1}", elapsedMs, id);
        }

        public void Off()
        {
            if (PythonEvaluation) { Stop(); return; }
            if (TrainActive) FinishTrain("cancelled");
            EndDmdPulse();
        }

        public void Stop()
        {
            try { Dispose(); }
            catch (Exception error) { ReportError(error); }
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            if (PythonEvaluation)
            {
                dmdFilesReady = false;
                if (drawer != null)
                {
                    Stage = "stopping Python Drawer";
                    evaluationResult = drawer.Finish(savedRows,out savedPulses,out firstOnSample);
                    pulseCommands = savedPulses;
                    drawer = null;
                }
                WriteLocator(StopReport());
                return;
            }
            if (dmdRecording != null) firstOnSample = dmdRecording.FirstOn;
            WriteLocator(StopReport());
            Stage = "closing the session";
            dmdFilesReady = false;
            try
            {
                try { if (TrainActive) FinishTrain("interrupted"); }
                finally { CloseDmd(); }
            }
            finally
            {
                if (dmdRecording != null)
                {
                    firstOnSample = dmdRecording.FirstOn;
                    savedRows = dmdRecording.SavedRows;
                    savedPulses = dmdRecording.Pulses;
                    dmdRecording.Dispose();
                    dmdRecording = null;
                }
            }
        }

        // The behavior writer must be flushed and closed before checking both file sizes.
        public void FinishReport()
        {
            if (savedPath == null) return;
            try { ShowRecordingSummary(savedPath, savedRows, savedPulses); }
            catch (Exception error) { ReportError(error); }
        }

        private static void Shuffle(string[] ids)
        {
            var random = new Random();
            for (int i = ids.Length - 1; i > 0; --i)
            {
                int j = random.Next(i + 1);
                string temp = ids[i];
                ids[i] = ids[j];
                ids[j] = temp;
            }
        }

        private const string DmdTrigger = "Dev1/port0/line0";
        private const string DmdFeedback = "Dev1/port0/line2";
        private const string DmdClock = "/Dev1/ai/SampleClock";
        private DmdControlMode runMode;
        private DmdRecording dmdRecording;
        private void RecordDmd(string id, int on, int ms)
        {
            if (dmdRecording != null) dmdRecording.Record(id, on, ms);
        }
        private bool dmdFilesReady;
        private string endReason;
        private bool controllerReady, aiStarted, ttlSeen, waitForCamera;
        private int pulseCommands;
        private string firstError;
        private int startMode;
        private long samplesRead;
        private string StopReport()
        {
            int current = currentMode;
            string reason = firstError ?? endReason ??
                ("Acquisition stopped during " + Stage + " (no explicit reason supplied).");
            string info = "Start clmode=" + startMode + ", final clmode=" + current +
                ", process=" + (IntPtr.Size * 8) + "-bit" + Environment.NewLine +
                "Samples read: " + samplesRead + " (" + (samplesRead / (double)sampleRate).ToString("F3") +
                " s), triggered start requested: " + waitForCamera + Environment.NewLine;
            if (!Enabled && !controllerReady)
                return info + "DMD logging disabled for this assay." + Environment.NewLine + reason;
            return info + RunReport();
        }

        private string RunReport()
        {
            return (PythonEvaluation ? "Python Drawer USB: " + evaluationResult + Environment.NewLine : "") +
                "Controller initialized: " + (controllerReady ? "YES" : "NO") +
                "  |  Mode: " + runMode + Environment.NewLine +
                "NI acquisition started: " + (aiStarted ? "YES" : "NO") +
                "  |  Camera start: " + (ttlSeen ? "detected" : waitForCamera ? "not detected" : "not requested") +
                Environment.NewLine + "DMD baseline ms: " + baselineMs + " | origin AI sample: " + origin +
                " | first ON AI sample: " + firstOnSample +
                " | seconds from origin: " + (firstOnSample >= 0 && origin >= 0 ?
                    ((firstOnSample - origin) / (double)sampleRate).ToString("F4") : "n/a") +
                Environment.NewLine + "Pulse calls completed: " + pulseCommands +
                " (each train counts once, optical delivery unverified)" + Environment.NewLine +
                (firstError ?? endReason ?? ("Acquisition ended during " + Stage));
        }
        public void NoteStop(string reason)
        {
            if (endReason == null) endReason = reason;
        }


        private void WriteLocator(string state)
        {
            try
            {
                File.WriteAllText(Path.Combine(Path.GetTempPath(), "BehaveAndScanSPIM-last-run.txt"),
                    DateTime.Now.ToString("O") + Environment.NewLine +
                    "clmode=" + currentMode + Environment.NewLine +
                    "Behavior folder: " + folder + Environment.NewLine + state);
            }
            catch (Exception ex) { Console.WriteLine("Recording locator unavailable: " + ex.Message); }
        }
        private void ShowRecordingSummary(string path, long rows, int pulses)
        {
            string info = StopReport() + Environment.NewLine + path + Environment.NewLine +
                path + ".dmd.bin" + Environment.NewLine + path + ".dmd.csv" + Environment.NewLine +
                rows + " saved samples, " + pulses + (PythonEvaluation ?
                " USB ON acknowledgments. Optical output unverified." : " ON records (train onsets from P0.2).");
            if (rows == 0)
                info += waitForCamera && !ttlSeen ? " No camera TTL detected." : " No acquisition block was saved.";
            if (pulses == 0)
                info += " No DMD pulses were logged.";
            if (new FileInfo(path).Length != rows * (path.EndsWith(".10chFlt", StringComparison.OrdinalIgnoreCase) ? 10L : 28L) * 4 ||
                     new FileInfo(path + ".dmd.bin").Length != rows * 14L)
                info += " WARNING: file sizes do not match the recorded sample count.";
            try { File.WriteAllText(path + ".dmd.status.txt", info); }
            catch (Exception e) { info += Environment.NewLine + "Status file failed: " + e.Message; }
            WriteLocator(info);
            Console.WriteLine(info);

        }

        private DMDController dmd;
        private string[] dmdOrder;
        private byte[] dmdRoiSnapshot;

        private static string SnapshotHash(byte[] bytes)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private void SaveRunSnapshot(string path)
        {
            var rois = dmd.RoiSet.Rois;
            string digest = SnapshotHash(dmdRoiSnapshot);
            var plan = new System.Text.StringBuilder("position,roi_number,roi_id,stack_id,class_id,roi_sha256\r\n");
            for (int i = 0; i < dmdOrder.Length; ++i)
            {
                var roi = rois.First(r => r.Id == dmdOrder[i]);
                plan.AppendFormat(System.Globalization.CultureInfo.InvariantCulture,
                    "{0},{1},\"{2}\",{3},{4},{5}\r\n", i + 1, rois.IndexOf(roi) + 1,
                    roi.Id.Replace("\"", "\"\""), roi.StackId, roi.ClassId, digest);
            }
            byte[] order = System.Text.Encoding.UTF8.GetBytes(plan.ToString());
            using (var file = new FileStream(path + ".dmd.rois.json", FileMode.CreateNew))
                file.Write(dmdRoiSnapshot, 0, dmdRoiSnapshot.Length);
            using (var file = new FileStream(path + ".dmd.order.csv", FileMode.CreateNew))
                file.Write(order, 0, order.Length);
            dmdRecording.OpenFiles(path, SnapshotHash(order));
        }
        private int dmdNext;
        private int dmdLastWindow = -1;
        private System.Threading.Tasks.Task dmdPulse;

        [System.Runtime.Serialization.DataContract]
        private sealed class DmdGeometry
        {
            [System.Runtime.Serialization.DataMember(Name = "dmd_size", IsRequired = true)]
            public int[] Size { get; set; }

            [System.Runtime.Serialization.DataMember(Name = "dmd_coordinates", IsRequired = true)]
            public double[][] Corners { get; set; }
        }

        [System.Runtime.Serialization.DataContract]
        private sealed class DmdMetadata
        {
            [System.Runtime.Serialization.DataMember(Name = "_calibration")]
            public DmdGeometry Calibration { get; set; }
        }

        private static T ReadDmdJson<T>(Stream stream)
        {
            var reader = new System.Runtime.Serialization.Json.DataContractJsonSerializer(
                typeof(T), new System.Runtime.Serialization.Json.DataContractJsonSerializerSettings
                { MaxItemsInObjectGraph = Int32.MaxValue });
            return (T)reader.ReadObject(stream);
        }

        private void OpenDmd()
        {
            Stage = "reading ROI and pattern JSON from " + SharedFolder;
            string roiPath = Path.Combine(SharedFolder, "applied roi.json");
            string patternPath = Path.Combine(SharedFolder, "dmd pattern.json");
            DmdRoiSet rois;
            // Hold a consistent pair only during startup. Do not keep network
            // handles open during the assay or reread the files on every frame.
            using (var patternFile = File.OpenRead(patternPath))
            using (var roiFile = File.OpenRead(roiPath))
            {
                var pattern = ReadDmdJson<DmdGeometry>(patternFile);
                byte[] snapshot;
                using (var copy = new MemoryStream())
                {
                    roiFile.CopyTo(copy);
                    snapshot = copy.ToArray();
                }
                DmdGeometry saved;
                using (var stream = new MemoryStream(snapshot, false))
                    saved = ReadDmdJson<DmdMetadata>(stream).Calibration;
                if (pattern == null || pattern.Size == null ||
                    !pattern.Size.SequenceEqual(new[] { DmdRoiSet.Width, DmdRoiSet.Height }) ||
                    pattern.Corners == null || pattern.Corners.Length != 4 ||
                    pattern.Corners.Any(p => p == null || p.Length != 2))
                    throw new InvalidDataException("Invalid Polygon1000 pattern geometry.");
                if (saved != null && (saved.Size == null || !pattern.Size.SequenceEqual(saved.Size) ||
                    saved.Corners == null || saved.Corners.Length != 4 ||
                    Enumerable.Range(0, 4).Any(i => saved.Corners[i] == null ||
                        !pattern.Corners[i].SequenceEqual(saved.Corners[i]))))
                    throw new InvalidDataException("The ROI calibration and DMD pattern corners differ. Recheck Drawer.");
                using (var stream = new MemoryStream(snapshot, false))
                    rois = DmdRoiSet.Load(stream);
                dmdRoiSnapshot = snapshot;
            }

            if (dmdFilesReady)
                throw new InvalidOperationException("Restart the recording to load a new ROI set or shuffle.");
            dmdOrder = rois.Rois.Select(roi => roi.Id).ToArray();
            Shuffle(dmdOrder);
            dmdNext = 0;
            dmdLastWindow = -1;
            Stage = runMode == DmdControlMode.Bnc
                ? "opening Python Polygon USB, P0.0 output and initial blank"
                : "opening Python Polygon USB and initial blank";
            dmd = new DMDController(
                AssayOutput.Open(SdkPath, runMode, DmdTrigger, RecordDmd), rois);
            controllerReady = true;
            Stage = "preparing acquisition";
            Console.WriteLine("DMD | {0} patterns | ROI IDs: {1}",
                dmdOrder.Length, String.Join(", ", dmdOrder));
        }

        private void EndDmdPulse()
        {
            var pulse = dmdPulse;
            if (pulse == null) return;
            dmdPulse = null;
            if (pulse.IsCompleted)
                pulse.GetAwaiter().GetResult(); // Surface asynchronous blanking errors.
            else
                dmd.Blank(); // Invalidates the older timer inside DMDController.
        }

        private void CloseDmd()
        {
            if (dmd == null) return;
            var controller = dmd;
            dmd = null;
            dmdOrder = null;
            try
            {
                if (dmdPulse != null && dmdPulse.IsCompleted)
                    dmdPulse.GetAwaiter().GetResult();
            }
            finally
            {
                dmdPulse = null;
                controller.Dispose(); // Blanks and releases USB even mid-pulse.
            }
        }

        public void ReportError(Exception error)
        {
            Console.Error.WriteLine(error);
            var group = error as AggregateException;
            Exception primary = error;
            while (primary is AggregateException && primary.InnerException != null)
                primary = primary.InnerException;
            bool initial = firstError == null;
            string detail = "Error during " + Stage + Environment.NewLine + primary.Message;
            if (initial) firstError = detail;
            string statusPath = Path.Combine(Path.GetTempPath(), "BehaveAndScanSPIM-DMD-last-error.txt");
            string message = RunReport();
            if (group != null)
                message += Environment.NewLine + "Multiple failures. Blanking unconfirmed. Keep illumination off.";
            try
            {
                string entry = DateTime.Now.ToString("O") + Environment.NewLine +
                    message + Environment.NewLine + error + Environment.NewLine;
                if (initial) File.WriteAllText(statusPath, entry);
                else File.AppendAllText(statusPath, entry);
                message += Environment.NewLine + statusPath;
            }
            catch (Exception logError) { Console.Error.WriteLine(logError); }
            if (initial && notify != null)
            {
                try { notify(message); }
                catch (Exception ex) { Console.Error.WriteLine(ex); }
            }
        }

        #region Device, ROI and recording implementation
        private interface IDmdPatternOutput : IDisposable
        {
            void DisplayPacked(byte[] pattern);
            void Blank();
        }

        private sealed class DMDController : IDisposable
        {
            private readonly object sync = new object();
            private readonly AssayOutput output;
            private readonly DmdRoiSet rois;
            private long command;
            private bool disposed;

            public DmdRoiSet RoiSet
            {
                get
                {
                    lock (sync)
                    {
                        return rois;
                    }
                }
            }
            // The controller owns output and releases it when disposed.
            public DMDController(AssayOutput output, DmdRoiSet rois)
            {
                if (output == null) throw new ArgumentNullException("output");
                if (rois == null) throw new ArgumentNullException("rois");
                this.output = output;
                this.rois = rois;
                BlankOnConnection();
            }

            private void BlankOnConnection()
            {
                try { output.Blank(); }
                catch (Exception error)
                {
                    try { output.Dispose(); }
                    catch (Exception cleanupError)
                    {
                        throw new AggregateException("Initial DMD blanking and release failed.", error, cleanupError);
                    }
                    throw;
                }
            }

            public void Blank()
            {
                lock (sync)
                {
                    CheckOpen();
                    command++;
                    output.Blank();
                }
            }

            public bool TrainDone { get { return output.TrainDone; } }

            public void StartTrain(HardwareTrain plan, Func<long> now)
            {
                lock (sync)
                {
                    CheckOpen();
                    command++;
                    output.StartTrain(rois.Pattern(plan.Id), plan, now);
                }
            }

            public Task PulseRoiAsync(string roiId, int durationMs = 500,
                CancellationToken cancellation = default(CancellationToken))
            {
                ValidatePulse(durationMs, cancellation);
                long started;
                lock (sync)
                {
                    CheckOpen();
                    started = ++command;
                    try { output.Pulse(rois.Pattern(roiId), roiId, durationMs); }
                    catch (Exception error)
                    {
                        try { output.Blank(); }
                        catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
                        throw;
                    }
                }
                return FinishPulseAsync(started, durationMs, cancellation);
            }

            private async Task FinishPulseAsync(long started, int durationMs, CancellationToken cancellation)
            {
                try { await Task.Delay(durationMs, cancellation).ConfigureAwait(false); }
                finally
                {
                    lock (sync)
                    {
                        // An older pulse must not blank a newer ROI command.
                        if (!disposed && command == started)
                        {
                            command++;
                            output.Blank();
                        }
                    }
                }
            }

            private static void ValidatePulse(int durationMs, CancellationToken cancellation)
            {
                if (durationMs <= 0) throw new ArgumentOutOfRangeException("durationMs");
                cancellation.ThrowIfCancellationRequested();
            }

            private void CheckOpen()
            {
                if (disposed) throw new ObjectDisposedException("DMDController");
            }

            public void Dispose()
            {
                lock (sync)
                {
                    if (disposed) return;
                    disposed = true;
                    command++;
                    var failures = new List<Exception>();
                    try { output.Blank(); } catch (Exception error) { failures.Add(error); }
                    try { output.Dispose(); } catch (Exception error) { failures.Add(error); }
                    if (failures.Count > 0) throw new AggregateException("DMD shutdown failed.", failures);
                }
            }
        }

        private sealed class DmdRoi
        {
            public string Id { get; private set; }
            public int ClassId { get; private set; }
            public int StackId { get; private set; }
            internal byte[] Pattern { get; private set; }

            internal DmdRoi(string id, int classId, int stackId, byte[] pattern)
            {
                Id = id;
                ClassId = classId;
                StackId = stackId;
                Pattern = pattern;
            }
        }

        private sealed class DmdRoiSet
        {
            public const int Width = 912;
            public const int Height = 1140;
            public const int PackedLength = Width * Height / 8;

            public ReadOnlyCollection<DmdRoi> Rois { get; private set; }
            public ReadOnlyDictionary<int, string> Classes { get; private set; }
            public string AffineTimestamp { get; private set; }
            public int StackCount { get; private set; }
            public int ImageWidth { get; private set; }
            public int ImageHeight { get; private set; }
            private readonly Dictionary<string, DmdRoi> byId;

            private DmdRoiSet(RoiFile file)
            {
                if (file == null || file.Version != 1 || file.Dimensions == null || file.Dimensions.Length != 3 ||
                    file.Dimensions.Any(value => value <= 0))
                    throw new InvalidDataException("Expected ROI version 1 and positive [stack count, height, width].");
                if (String.IsNullOrWhiteSpace(file.AffineTimestamp))
                    throw new InvalidDataException("The ROI file has no applied calibration. Save compatible calibrated ROIs in DMD Drawer.");
                if (file.Classes == null || file.Classes.Length == 0)
                    throw new InvalidDataException("The ROI file has no classes.");

                var classes = new Dictionary<int, string>();
                foreach (ClassFile group in file.Classes)
                {
                    if (group == null || group.Id < 0 || group.Id > 9 ||
                        String.IsNullOrWhiteSpace(group.Label) || classes.ContainsKey(group.Id))
                        throw new InvalidDataException("ROI classes need unique IDs from 0 to 9 and labels.");
                    classes.Add(group.Id, group.Label);
                }
                if (file.Rois == null || file.Rois.Length == 0)
                    throw new InvalidDataException("Draw and save at least one ROI before loading this file.");

                StackCount = file.Dimensions[0];
                ImageHeight = file.Dimensions[1];
                ImageWidth = file.Dimensions[2];
                AffineTimestamp = file.AffineTimestamp;
                byId = new Dictionary<string, DmdRoi>(StringComparer.Ordinal);
                var rois = new List<DmdRoi>();
                foreach (RoiEntry item in file.Rois)
                {
                    if (item == null || String.IsNullOrWhiteSpace(item.Id) || byId.ContainsKey(item.Id) ||
                        !classes.ContainsKey(item.ClassId) || item.StackId < 1 || item.StackId > StackCount)
                        throw new InvalidDataException("An ROI has an invalid ID, class, or one-based stack ID.");
                    if (item.DmdCoordinates == null)
                        throw new InvalidDataException("ROI " + item.Id + " has no calibrated DMD coordinates.");
                    byte[] pattern = DmdRasterizer.Pack(item.DmdCoordinates);
                    if (!pattern.Any(value => value != 0))
                        throw new InvalidDataException("ROI " + item.Id + " is outside the DMD frame.");
                    var roi = new DmdRoi(item.Id, item.ClassId, item.StackId, pattern);
                    byId.Add(roi.Id, roi);
                    rois.Add(roi);
                }
                Rois = rois.AsReadOnly();
                Classes = new ReadOnlyDictionary<int, string>(classes);
            }

            internal static DmdRoiSet Load(Stream stream)
            {
                return new DmdRoiSet(ReadDmdJson<RoiFile>(stream));
            }

            internal byte[] Pattern(string roiId)
            {
                DmdRoi roi;
                if (roiId == null || !byId.TryGetValue(roiId, out roi))
                    throw new ArgumentException("Unknown ROI ID: " + roiId, "roiId");
                return roi.Pattern;
            }

            [DataContract]
            private sealed class RoiFile
            {
                [DataMember(Name = "version", IsRequired = true)] public int Version;
                [DataMember(Name = "dimensions", IsRequired = true)] public int[] Dimensions;
                [DataMember(Name = "affine_timestamp", IsRequired = true)] public string AffineTimestamp;
                [DataMember(Name = "classes", IsRequired = true)] public ClassFile[] Classes;
                [DataMember(Name = "rois", IsRequired = true)] public RoiEntry[] Rois;
            }

            [DataContract]
            private sealed class ClassFile
            {
                [DataMember(Name = "id", IsRequired = true)] public int Id;
                [DataMember(Name = "label", IsRequired = true)] public string Label;
            }

            [DataContract]
            private sealed class RoiEntry
            {
                [DataMember(Name = "id", IsRequired = true)] public string Id;
                [DataMember(Name = "class_id", IsRequired = true)] public int ClassId;
                [DataMember(Name = "stack_id", IsRequired = true)] public int StackId;
                [DataMember(Name = "dmd_coordinates", IsRequired = true)] public double[][] DmdCoordinates;
            }

        }

        private static class DmdRasterizer
        {
            private sealed class Edge
            {
                internal int X0, Y0, MinX, MaxX, MinY, MaxY;
                internal float Slope;

                internal Edge(int x0, int y0, int x1, int y1)
                {
                    X0 = x0;
                    Y0 = y0;
                    MinX = Math.Min(x0, x1);
                    MaxX = Math.Max(x0, x1);
                    MinY = Math.Min(y0, y1);
                    MaxY = Math.Max(y0, y1);
                    Slope = y0 == y1 ? 0 : (float)(((double)x1 - x0) / ((double)y1 - y0));
                }

                internal float XAt(int y)
                {
                    return (float)((long)y - Y0) * Slope + X0;
                }
            }

            internal static byte[] Pack(double[][] points)
            {
                if (points == null || points.Length < 3)
                    throw new InvalidDataException("An ROI needs at least three calibrated [x, y] vertices.");
                var vertices = new int[points.Length, 2];
                for (int i = 0; i < points.Length; i++)
                {
                    if (points[i] == null || points[i].Length != 2)
                        throw new InvalidDataException("Every ROI vertex must contain an x and y coordinate.");
                    for (int axis = 0; axis < 2; axis++)
                    {
                        double value = points[i][axis];
                        if (Double.IsNaN(value) || Double.IsInfinity(value) || value <= Int32.MinValue || value >= Int32.MaxValue)
                            throw new InvalidDataException("ROI coordinates must be finite 32-bit mirror indices.");
                        // This matches numpy.rint used by DMD Drawer's rasterizer.
                        vertices[i, axis] = (int)Math.Round(value, MidpointRounding.ToEven);
                    }
                }

                var result = new byte[DmdRoiSet.PackedLength];
                var edges = new List<Edge>();
                int minY = DmdRoiSet.Height - 1;
                int maxY = 0;
                for (int i = 0; i < points.Length; i++)
                {
                    int next = (i + 1) % points.Length;
                    var edge = new Edge(vertices[i, 0], vertices[i, 1], vertices[next, 0], vertices[next, 1]);
                    minY = Math.Min(minY, edge.MinY);
                    maxY = Math.Max(maxY, edge.MaxY);
                    if (edge.MinY == edge.MaxY)
                        FillSpan(result, edge.MinY, edge.MinX, edge.MaxX);
                    else
                        edges.Add(edge);
                }

                minY = Math.Max(0, minY);
                maxY = Math.Min(DmdRoiSet.Height, maxY);
                var intersections = new float[edges.Count * 2];
                for (int y = minY; y <= maxY; y++)
                {
                    int count = 0;
                    for (int i = 0; i < edges.Count; i++)
                    {
                        Edge edge = edges[i];
                        if (y < edge.MinY || y > edge.MaxY) continue;
                        float x = edge.XAt(y);
                        if (y == edge.MaxY && y < maxY)
                        {
                            intersections[count++] = x;
                        }
                        else if ((y == edge.MinY || y == edge.MaxY) && edge.Slope != 0)
                        {
                            x = ConnectedCorner(edges, i, y, x);
                        }
                        intersections[count++] = x;
                    }
                    Array.Sort(intersections, 0, count);
                    for (int i = 1; i < count; i += 2)
                        FillSpan(result, y, RoundAway(intersections[i - 1]), RoundToward(intersections[i]));
                }
                return result;
            }

            private static float ConnectedCorner(List<Edge> edges, int index, int y, float x)
            {
                Edge edge = edges[index];
                int adjacentY = y + (y == edge.MaxY ? -1 : 1);
                float adjacentX = edge.XAt(adjacentY);
                for (int k = 0; k < index; k++)
                {
                    Edge other = edges[k];
                    if ((y != other.MinY && y != other.MaxY) || other.Slope == 0 ||
                        RoundAway(x) != RoundAway(other.XAt(y)) ||
                        adjacentY < other.MinY || adjacentY > other.MaxY)
                        continue;
                    float otherX = other.XAt(adjacentY);
                    if (x > adjacentX + 1 && x > otherX + 1)
                        return RoundAway(Math.Max(adjacentX, otherX)) + 1;
                    if (x < adjacentX - 1 && x < otherX - 1)
                        return RoundAway(Math.Min(adjacentX, otherX)) - 1;
                    break;
                }
                return x;
            }

            private static int RoundAway(float x)
            {
                return (int)Math.Round(x, MidpointRounding.AwayFromZero);
            }

            private static int RoundToward(float x)
            {
                return (int)(x >= 0 ? Math.Ceiling(x - 0.5) : -Math.Ceiling(-x - 0.5));
            }

            private static void FillSpan(byte[] target, int y, int left, int right)
            {
                if (y < 0 || y >= DmdRoiSet.Height) return;
                left = Math.Max(0, left);
                right = Math.Min(DmdRoiSet.Width - 1, right);
                if (left > right) return;
                int first = y * (DmdRoiSet.Width / 8) + left / 8;
                int last = y * (DmdRoiSet.Width / 8) + right / 8;
                byte firstMask = (byte)(255 >> (left & 7));
                byte lastMask = (byte)(255 << (7 - (right & 7)));
                if (first == last)
                    target[first] |= (byte)(firstMask & lastMask);
                else
                {
                    target[first] |= firstMask;
                    for (int i = first + 1; i < last; i++) target[i] = 255;
                    target[last] |= lastMask;
                }
            }
        }


        private interface IExternalProjector : IDmdPatternOutput
        {
            void Arm(byte[] pattern, int durationMs);
        }

        // One private child per acquisition. No shell, sockets, or shared command files.
        private sealed class PythonProjector : IExternalProjector
        {
            private readonly System.Diagnostics.Process child;
            private bool failed, closed;
            private volatile string lastError;
            private string missingConfig;
            private readonly string tracePath = Path.Combine(Path.GetTempPath(), "BehaveAndScanSPIM-bridge.txt");
            private readonly object traceLock = new object();
            private void TraceStartup(string text)
            {
                lock (traceLock)
                {
                    try { File.AppendAllText(tracePath, DateTime.Now.ToString("O") + " " + text + Environment.NewLine); }
                    catch (Exception ex) { Console.Error.WriteLine(ex.Message); }
                }
            }

            internal PythonProjector(string sdk, DmdControlMode mode)
            {
                string python = Environment.GetEnvironmentVariable("DMD_PYTHON");
                if (String.IsNullOrWhiteSpace(python))
                    python = @"C:\ProgramData\miniconda3\envs\dmd\python.exe";
                string root = AppDomain.CurrentDomain.BaseDirectory;
                string script = new[] { "dmd_bridge.py", @"..\..\StimAndSwim\dmd_bridge.py",
                    @"..\..\..\StimAndSwim\dmd_bridge.py" }
                    .Select(p => Path.GetFullPath(Path.Combine(root, p))).FirstOrDefault(File.Exists);
                if (!File.Exists(python)) throw new FileNotFoundException("Set DMD_PYTHON to 64-bit python.exe: " + python);
                if (script == null) throw new FileNotFoundException("Put dmd_bridge.py in StimAndSwim or beside the EXE.");
                bool bnc = mode == DmdControlMode.Bnc;
                child = new System.Diagnostics.Process();
                child.StartInfo = new System.Diagnostics.ProcessStartInfo(python,
                    "-I -u \"" + script + "\" \"" + Path.GetFullPath(sdk) + "\"" + (bnc ? " --bnc" : ""))
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                child.ErrorDataReceived += (s,e) => { if (e.Data != null) { lastError = e.Data; TraceStartup(e.Data); } };
                try
                {
                    TraceStartup("Starting " + python + " " + script);
                    child.Start();
                    TraceStartup("Worker PID " + child.Id);
                    child.BeginErrorReadLine();
                    Exchange(null, bnc ? "BNC_READY" : "READY", 180000);
                    TraceStartup(bnc ? "C# received BNC_READY" : "C# received READY");
                    if (missingConfig != null)
                    {
                        TraceStartup("WARNING: missing factory configuration " + missingConfig +
                            ". Optical alignment unverified. Verify geometry before use.");
                    }
                }
                catch { failed = true; Dispose(); throw; }
            }

            private void Exchange(string message, string expected, int timeout = 3000)
            {
                if (failed || closed) throw new IOException("Python DMD connection unavailable. Verify blanking.");
                try
                {
                    var request = Task.Run(() => {
                        if (message != null)
                        {
                            byte[] bytes = System.Text.Encoding.ASCII.GetBytes(message + "\n");
                            var input = child.StandardInput.BaseStream;
                            input.Write(bytes, 0, bytes.Length);
                            input.Flush();
                        }
                        while (true)
                        {
                            string line = child.StandardOutput.ReadLine();
                            if (line == null || line == expected || line.StartsWith("ERROR ", StringComparison.Ordinal))
                                return line;
                            if ((expected == "READY" || expected == "BNC_READY") && line.StartsWith("MISSING_DCG ", StringComparison.Ordinal))
                                missingConfig = line.Substring("MISSING_DCG ".Length);
                            else if (!line.StartsWith("(EE) No valid USB3 device detected.", StringComparison.Ordinal))
                                return line;
                            TraceStartup(line);
                        }
                    });
                    if (!request.Wait(timeout))
                    {
                        string detail = "Python DMD timeout waiting for " + expected + " after " +
                            timeout + " ms. Blanking unconfirmed. Worker PID " + child.Id +
                            ". Last worker message: " + (lastError ?? "none") + Environment.NewLine + tracePath;
                        TraceStartup(detail);
                        throw new TimeoutException(detail);
                    }
                    if (request.Result != expected)
                        throw new IOException("Python DMD: " + (request.Result ?? lastError ?? "worker exited unexpectedly"));
                }
                catch { failed = true; throw; }
            }

            internal void ShowTimed(byte[] pattern, int ms)
            {
                Exchange("USB " + ms + " " + Convert.ToBase64String(pattern), "OK");
            }
            public void DisplayPacked(byte[] pattern) { throw new NotSupportedException("Use timed pulses."); }
            public void Arm(byte[] pattern, int ms)
            {
                Exchange("ARM " + ms + " " + Convert.ToBase64String(pattern), "OK");
            }
            public void ArmTrain(byte[] pattern, HardwareTrain train)
            {
                Exchange("TRAIN " + train.Width + " " + train.Duration + " " +
                    Convert.ToBase64String(pattern), "OK");
            }
            public void Blank() { Exchange("BLANK", "OK"); }

            public void Dispose()
            {
                if (closed) return;
                try { if (!failed) Exchange("QUIT", "CLOSED", 60000); }
                finally
                {
                    closed = true;
                    try { child.StandardInput.Close(); } catch (InvalidOperationException) { }
                    finally { child.Dispose(); }
                }
            }
        }

        private sealed class HardwareTrain
        {
            internal readonly string Id;
            internal readonly int Event, Rate, Hz, Width, Duration, Count, Period, High, Lead;
            internal readonly byte[] Wave;
            internal long Before, After, First = -1, OffAt = -1;
            internal int Seen;
            internal bool Complete;

            internal HardwareTrain(string id, int evt, int rate, int hz, int width, int duration)
            {
                // Conservative API bounds for this 6 kHz acquisition. No rounding or partial cycles.
                if (rate != 6000 || hz < 1 || hz > 100 || rate % hz != 0 ||
                    duration < 1 || duration > 60000 || duration * hz % 1000 != 0 ||
                    width < 1 || width > 1000 || (width + 1) * hz > 1000)
                    throw new ArgumentException("Use 1–100 Hz dividing 6000, whole cycles up to 60 s, and at least 1 ms each ON and OFF.");
                Id = id; Event = evt; Rate = rate; Hz = hz; Width = width; Duration = duration;
                Period = rate / hz; High = rate * width / 1000; Count = duration * hz / 1000;
                Lead = rate / 100; // 10 ms LOW guard, then 1 ms rising-edge triggers.
                Wave = new byte[Lead + Period * Count];
                for (int k = 0; k < Count; ++k)
                    for (int i = 0; i < rate / 1000; ++i) Wave[Lead + k * Period + i] = 1;
            }
        }

        private sealed class NiTriggerLine : IDisposable
        {
            private readonly string port;
            private DaqTask task;
            private DaqDigitalWriter writer;
            private bool buffered;
            public NiTriggerLine(string line) { port = line; OpenLow(); }

            private void OpenLow()
            {
                task = new DaqTask("DmdTrigger");
                try
                {
                    task.DOChannels.CreateChannel(port, "", DaqChannelGrouping.OneChannelForAllLines);
                    writer = new DaqDigitalWriter(task.Stream);
                    task.Start();
                    writer.WriteSingleSampleSingleLine(false, false);
                }
                catch { task.Dispose(); task = null; throw; }
            }

            public void Prepare(HardwareTrain train)
            {
                Write(false);
                task.Dispose();
                task = null;
                buffered = true;
                task = new DaqTask("DmdTrain");
                task.DOChannels.CreateChannel(port, "", DaqChannelGrouping.OneChannelForAllLines);
                task.Timing.ConfigureSampleClock(DmdClock, train.Rate,
                    NationalInstruments.DAQmx.SampleClockActiveEdge.Rising,
                    NationalInstruments.DAQmx.SampleQuantityMode.FiniteSamples, train.Wave.Length);
                writer = new DaqDigitalWriter(task.Stream);
                writer.WriteMultiSamplePort(false, train.Wave);
                task.Control(NationalInstruments.DAQmx.TaskAction.Commit);
            }

            public void Start() { task.Start(); }
            public bool Buffered { get { return buffered; } }
            public void StopBuffered()
            {
                if (!buffered || task == null) return;
                var previous = task;
                task = null;
                previous.Dispose();
            }
            public bool Done { get { return buffered && task.IsDone; } }
            public void Write(bool high)
            {
                if (buffered)
                {
                    if (high) throw new InvalidOperationException("NI waveform already armed.");
                    try { if (task != null) task.Dispose(); }
                    finally { task = null; buffered = false; OpenLow(); }
                    return;
                }
                if (task == null) throw new IOException("Trigger output unavailable.");
                writer.WriteSingleSampleSingleLine(false, high);
            }

            public void Dispose()
            {
                try { Write(false); }
                finally { if (task != null) task.Dispose(); }
            }
        }

        // DMDController serializes commands, timer blanks and disposal under one lock.
        private sealed class AssayOutput : IDmdPatternOutput
        {
            private readonly IExternalProjector projector;
            private readonly NiTriggerLine line;
            private readonly Action<string,int,int> record;
            private string active;
            private bool unknown;

            internal static AssayOutput Open(string sdk, DmdControlMode mode, string port, Action<string,int,int> record)
            {
                var projector = new PythonProjector(sdk, mode);
                try
                {
                    return new AssayOutput(projector, mode == DmdControlMode.Bnc ? new NiTriggerLine(port) : null, record);
                }
                catch { projector.Dispose(); throw; }
            }

            internal AssayOutput(IExternalProjector projector, NiTriggerLine line, Action<string,int,int> record)
            {
                this.projector = projector;
                this.line = line;
                this.record = record;
            }

            public void DisplayPacked(byte[] pattern)
            {
                throw new InvalidOperationException("Use timed ROI pulses with assay output.");
            }

            internal bool TrainDone { get { return line.Done; } }

            internal void StartTrain(byte[] pattern, HardwareTrain train, Func<long> now)
            {
                if (active != null || line == null) throw new InvalidOperationException("BNC output busy or missing.");
                line.Prepare(train);
                ((PythonProjector)projector).ArmTrain(pattern, train);
                train.Before = now();
                line.Start();
                train.After = now();
                if (train.After < train.Before || train.After - train.Before >= train.Lead)
                    throw new IOException("Uncertain NI waveform start. Check the AI clock.");
            }

            internal void Pulse(byte[] pattern, string id, int durationMs)
            {
                if (active != null) Blank();
                active = id;
                unknown = true;
                if (line == null)
                {
                    var worker = projector as PythonProjector;
                    if (worker != null) worker.ShowTimed(pattern, durationMs);
                    else projector.DisplayPacked(pattern);
                }
                else
                {
                    line.Write(false);
                    projector.Arm(pattern, durationMs);
                    line.Write(true);
                }
                unknown = false;
                record(id, 1, durationMs);
                // Rising edge starts the programmed exposure. The low edge ends only the trigger.
                if (line != null) { Thread.Sleep(1); line.Write(false); }
            }

            public void Blank()
            {
                try
                {
                    if (line != null && line.Buffered)
                    {
                        try { line.StopBuffered(); }
                        finally
                        {
                            try { projector.Blank(); }
                            finally { line.Write(false); }
                        }
                    }
                    else
                    {
                        try { if (line != null) line.Write(false); }
                        finally { projector.Blank(); }
                    }
                }
                catch
                {
                    record(active, -1, 0);
                    throw;
                }
                if (active != null)
                {
                    if (unknown) record(active, -1, 0);
                    record(active, 0, 0);
                    active = null;
                    unknown = false;
                }
            }

            public void Dispose()
            {
                try { if (line != null) line.Dispose(); }
                finally { projector.Dispose(); }
            }
        }

        // Register DI before AI starts. Each AI block consumes an equal DI block,
        // including blocks skipped by the ephys file writer.
        private sealed class DmdRecording : IDisposable
        {
            private DaqTask feedback;
            private DaqDigitalReader reader;
            private readonly Func<long> acquired;
            private readonly object gate = new object();
            private StreamWriter events;
            private BinaryWriter data;
            private long read, blockStart;
            private uint[] markers;
            private int blockSize;
            private readonly DmdControlMode mode;
            private readonly int rate;
            private readonly Queue<Tuple<long,int,int>> pending = new Queue<Tuple<long,int,int>>();
            private int state, pulse, current;
            private bool closed;

            internal long FirstOn = -1;
            internal long SavedRows { get; private set; }
            internal int Pulses { get { return pulse; } }

            internal DmdRecording(DmdControlMode mode, int rate, Func<long> acquired)
            {
                this.mode = mode;
                this.rate = rate;
                this.acquired = acquired;
            }

            private string orderSuffix;
            internal void OpenFiles(string path, string orderHash = null)
            {
                if (string.IsNullOrWhiteSpace(path))
                    throw new ArgumentException("Missing DMD recording path.");
                events = new StreamWriter(new FileStream(path + ".dmd.csv", FileMode.CreateNew, FileAccess.Write, FileShare.Read));
                events.AutoFlush = true;
                events.WriteLine("ai_sample,command_on,pulse_id,roi_id,requested_ms,mode,sample_rate_hz" + (orderHash == null ? "" : ",order_sha256") + ",train_event,train_index,train_count,train_hz");
                events.WriteLine("0,0,0,,0,{0},{1}{2},,,,", mode, rate, orderHash == null ? "" : "," + orderHash);
                orderSuffix = orderHash == null ? "" : "," + orderHash;
                data = new BinaryWriter(new FileStream(path + ".dmd.bin", FileMode.CreateNew, FileAccess.Write, FileShare.Read));
            }

            internal void StartFeedback(string input, string clock)
            {
                if (mode != DmdControlMode.Bnc) return;
                feedback = new DaqTask("DmdFeedback");
                feedback.DIChannels.CreateChannel(input, "", DaqChannelGrouping.OneChannelForAllLines);
                feedback.Timing.ConfigureSampleClock(clock, rate, NationalInstruments.DAQmx.SampleClockActiveEdge.Rising,
                    NationalInstruments.DAQmx.SampleQuantityMode.ContinuousSamples, 100000);
                reader = new DaqDigitalReader(feedback.Stream);
                feedback.Start();
            }

            internal HardwareTrain Train { get; private set; }
            private StreamWriter trains;
            private bool previousHigh;
            internal long Now() { return acquired(); }

            internal void BeginTrain(HardwareTrain plan, string path)
            {
                if (trains == null)
                {
                    trains = new StreamWriter(new FileStream(path + ".dmd.trains.csv", FileMode.CreateNew, FileAccess.Write, FileShare.Read));
                    trains.AutoFlush = true;
                    trains.WriteLine("event_id,roi_id,status,hz,width_ms,duration_ms,requested_count,feedback_count,start_before_ai,start_after_ai,first_feedback_ai,lead_samples,period_samples,rate_hz");
                }
                Train = plan;
                LogTrain("requested");
            }

            internal void LogTrain(string status)
            {
                var t = Train;
                trains.WriteLine("{0},\"{1}\",{2},{3},{4},{5},{6},{7},{8},{9},{10},{11},{12},{13}",
                    t.Event, t.Id.Replace("\"", "\"\""), status, t.Hz, t.Width, t.Duration,
                    t.Count, t.Seen, t.Before, t.After, t.First, t.Lead, t.Period, rate);
            }

            internal void EndTrain(string status)
            {
                var t = Train;
                try
                {
                    if (t.OffAt >= 0)
                    {
                        // A cutoff has no verified end. Mark the last event uncertain.
                        RecordAt(read, t.Id, -1, 0);
                        RecordAt(read, t.Id, 0, 0);
                    }
                    LogTrain(status);
                }
                finally { Train = null; }
            }

            // P0.2 marks onset only. The nominal OFF uses the programmed exposure.
            private string Observe(long n, bool rising)
            {
                var t = Train;
                if (t == null || n < t.Before) return null;
                if (t.OffAt == n)
                {
                    RecordAt(n, t.Id, 0, 0);
                    t.OffAt = -1;
                }
                long earliest = t.First < 0 ? t.Before + t.Lead : t.First + t.Seen * t.Period;
                long latest = t.First < 0 ? t.After + t.Lead : earliest;
                const int tolerance = 6; // 1 ms on the shared 6 kHz clock
                if (rising)
                {
                    if (t.Seen >= t.Count || n < earliest - tolerance || n > latest + tolerance || t.OffAt >= 0)
                        return "Unexpected P0.2 edge at AI sample " + n;
                    if (t.First < 0) t.First = n;
                    ++t.Seen;
                    RecordAt(n, t.Id, 1, t.Width);
                    t.OffAt = n + t.High;
                }
                else if (t.Seen < t.Count && n > latest + tolerance)
                    return "Missing P0.2 feedback for train pulse " + (t.Seen + 1) + " of " + t.Count +
                        ". Check external retriggering and TRIG OUT.";
                if (n >= t.After + t.Wave.Length && t.Seen == t.Count && t.OffAt < 0)
                    t.Complete = true;
                return null;
            }

            internal void Record(string id, int on, int ms)
            {
                lock (gate)
                {
                    if (closed || events == null) return;
                    RecordAt(acquired(), id, on, ms);
                }
            }

            private void RecordAt(long sample, string id, int on, int ms)
            {
                    if (on == 1)
                    {
                        if (pulse == 0) FirstOn = sample;
                        pulse++;
                    }
                    pending.Enqueue(Tuple.Create(sample, on, pulse));
                    events.WriteLine("{0},{1},{2},\"{3}\",{4},{5},{6}", sample, on, pulse,
                        (id ?? "").Replace("\"", "\"\""), ms, mode, rate.ToString() + orderSuffix +
                            (Train == null ? ",,,," : String.Format(",{0},{1},{2},{3}",
                                Train.Event, Train.Seen, Train.Count, Train.Hz)));
            }

            internal void Read(int count)
            {
                Accept(count, reader == null ? null : reader.ReadMultiSamplePortUInt32(count));
            }

            internal void Accept(int count, uint[] values)
            {
                if (mode == DmdControlMode.Bnc && (values == null || values.Length != count))
                    throw new InvalidDataException("DMD feedback block missing or incomplete.");
                markers = values;
                blockStart = read;
                blockSize = count;
                read += count;
            }

            internal void Save()
            {
                if (data == null) throw new InvalidOperationException("DMD binary writer was not opened.");
                lock (gate)
                {
                    string failure = null;
                    for (int i = 0; i < blockSize; i++)
                    {
                        long n = blockStart + i;
                        bool high = markers != null && markers[i] != 0;
                        if (failure == null) failure = Observe(n, high && !previousHigh);
                        else if (Train != null && Train.OffAt == n)
                        {
                            RecordAt(n, Train.Id, 0, 0);
                            Train.OffAt = -1;
                        }
                        previousHigh = high;
                        while (pending.Count > 0 && pending.Peek().Item1 <= n)
                        {
                            var change = pending.Dequeue();
                            state = change.Item2;
                            current = state == 1 ? change.Item3 : 0;
                        }
                        data.Write(n);
                        data.Write((sbyte)state);
                        data.Write(current);
                        data.Write((sbyte)(markers == null ? -1 : markers[i] == 0 ? 0 : 1));
                    }
                    data.Flush();
                    SavedRows += blockSize;
                    if (failure != null) throw new IOException(failure);
                }
            }

            public void Dispose()
            {
                lock (gate)
                {
                    if (closed) return;
                    closed = true;
                    try { if (feedback != null) feedback.Dispose(); }
                    finally
                    {
                        try { if (data != null) data.Dispose(); }
                        finally
                        {
                            try { if (events != null) events.Dispose(); }
                            finally { if (trains != null) trains.Dispose(); }
                        }
                    }
                }
            }
        }

        #endregion
    }
}
/*
The Python Imaging Library (PIL) is

    Copyright © 1997-2011 by Secret Labs AB
    Copyright © 1995-2011 by Fredrik Lundh and contributors

Pillow is the friendly PIL fork. It is

    Copyright © 2010 by Jeffrey 'Alex' Clark and contributors

Like PIL, Pillow is licensed under the open source MIT-CMU License:

By obtaining, using, and/or copying this software and/or its associated
documentation, you agree that you have read, understood, and will comply
with the following terms and conditions:

Permission to use, copy, modify and distribute this software and its
documentation for any purpose and without fee is hereby granted,
provided that the above copyright notice appears in all copies, and that
both that copyright notice and this permission notice appear in supporting
documentation, and that the name of Secret Labs AB or the author not be
used in advertising or publicity pertaining to distribution of the software
without specific, written prior permission.

SECRET LABS AB AND THE AUTHOR DISCLAIMS ALL WARRANTIES WITH REGARD TO THIS
SOFTWARE, INCLUDING ALL IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS.
IN NO EVENT SHALL SECRET LABS AB OR THE AUTHOR BE LIABLE FOR ANY SPECIAL,
INDIRECT OR CONSEQUENTIAL DAMAGES OR ANY DAMAGES WHATSOEVER RESULTING FROM
LOSS OF USE, DATA OR PROFITS, WHETHER IN AN ACTION OF CONTRACT, NEGLIGENCE
OR OTHER TORTIOUS ACTION, ARISING OUT OF OR IN CONNECTION WITH THE USE OR
PERFORMANCE OF THIS SOFTWARE.
*/
