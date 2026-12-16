# Add DMD control to BehaveAndScanSPIM

Back up your project before editing.

## 1. Copy the files

Extract the DMD package. Open your own project’s `StimAndSwim` folder. Copy individual files into it so you don’t create a nested `StimAndSwim/StimAndSwim` folder.

| File | What to do |
| --- | --- |
| `DMDcontrol.cs` | Copy the class here. Keep only one compiled copy. |
| `dmd_drawer.py` | Copy the Python worker here for the single-pulse test. If distributing the executable separately, put the worker beside the EXE too. |
| `dmd_bridge.py` | Keep the existing copy for legacy modes and hardware trains. |
| `StimEphysOscilloscopeControl.cs` | Edit your existing file in section 4. The attached `(2)` file is a reference copy. |

## 2. Add DMDcontrol.cs to the project

1. Open the solution (`.sln`) in Visual Studio. Choose **View → Solution Explorer**.
2. Expand the solution. Right-click **StimAndSwim** under the **BehaveAndScanSPIM** C# project. If the folder is absent, right-click the C# project itself. Adding a file at the solution level alone leaves it outside the build.
3. Select **Add → Existing Item…** (`Shift+Alt+A`), select `StimAndSwim\DMDcontrol.cs`, then click **Add**. If it is already listed, skip this step.
4. Select `DMDcontrol.cs`, press **F4**, and verify **Build Action → Compile**. The Python files run separately.

## 3. Add the Visual Studio references

### Add reference packages

1. In **Solution Explorer**, expand **BehaveAndScanSPIM** and right-click **References → Add Reference…**.
2. In **Reference Manager**, select **Assemblies → Framework** on the left.
3. Search for `System.Runtime.Serialization`. **Check the box** beside **System.Runtime.Serialization**, then click **OK**.
4. Expand **References** and confirm that `System.Runtime.Serialization` appears without a warning icon. Choose **Build → Rebuild Solution**.

## 4. Edit StimEphysOscilloscopeControl.cs

Line numbers may differ depending on your own file. Use **Ctrl+F** for the quoted names as line numbers shift.

### (a) Add the DMD object and recording helper · lines 251–269

Immediately before `public struct StimState`, insert the following block once.

```csharp
        public readonly DMDControl.DMD DMD = new DMDControl.DMD();

        private void OpenRecordingFiles(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return;
            string directory = Directory.CreateDirectory(folder.Trim()).FullName;
            for (int number = 0; ; number++)
            {
                string name = number == 0 ? "res.10chFlt" : "-" + number + "res.10chFlt";
                string path = Path.Combine(directory, name);
                if (File.Exists(path) || DMD.FilesExist(path)) continue;
                fs_ephys = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                writeFileStreamEP = new BinaryWriter(fs_ephys);
                DMD.OpenRecording(path, () => checked((long)EphysInputTask.Stream.TotalSamplesAcquiredPerChannel));
                return;
            }
        }

        public struct StimState...
```

### StartEphys(object sender)

#### (b) Insert the `DMD.Begin` call between the two existing lines. 

```csharp
            senderWindow = (Window1)sender;

            DMD.Begin(senderWindow.InstStimParams.clmode, senderWindow.triggerStart, sampleRate,
                senderWindow.fileNameEP, message => senderWindow.Dispatcher.BeginInvoke(
                    new Action(() => System.Windows.MessageBox.Show(message, "DMD error"))));

            reset_switchDisp();
```

#### (b1) Call the recording helper ·

Immediately after `writeFileStreamEP = null;`, replace **only** the line `if (senderWindow.fileNameEP != null)` with these lines.

```csharp
            if (DMD.Enabled)
            {
                OpenRecordingFiles(senderWindow.fileNameEP);
            }
            else if (senderWindow.fileNameEP != null)
```

Keep the original opening brace below it so it now belongs to the `else if`. 

#### (c) and (d) Start acquisition in order

Replace `EphysInputTask.Start(); stopwatch.Start();` with follows:

```csharp
            DMD.StartFeedback();
            EphysInputTask.Start();
            DMD.AcquisitionStarted();
            stopwatch.Start();
```

### EphysInputRead()

#### (e) Register each incoming block · line 415

Add the second line immediately after `readData = EphysReader.ReadMultiSample(100);`:

```csharp
                readData = EphysReader.ReadMultiSample(100);
                DMD.ReadBlock(readData.GetLength(1));
```

#### (f) Record the camera trigger · line 435

Inside the `ttt` loop, replace `if (greenTrig || redTrig) { triggerGo = true; break; }` with the following block. 

```csharp
                        if (greenTrig || redTrig)
                        {
                            DMD.CameraStarted(ttt);
                            triggerGo = true;
                            break;
                        }
```

#### (g) Decide whether to save · line 482

Replace `if (senderWindow.writeOnEP && writeFileStreamEP != null)` with the following condition:

```csharp
                if (DMD.ShouldSave(senderWindow.writeOnEP) && writeFileStreamEP != null)
```

#### (g1) Save one DMD block per written ephys block · lines 569–595

Find `writeFileStreamEP.Write((float)stimParam2);`. Insert **only** `DMD.SaveBlock();` immediately **after** the closing brace of the `for (int mm = 0; ...)` loop, still inside the duration check’s `else` block. Use the surrounding lines below to check placement.

```csharp
                            writeFileStreamEP.Write((float)stimParam1);
                            writeFileStreamEP.Write((float)stimParam2);
                        }
                        DMD.SaveBlock();
                    }
                }
```

### stopEphysLocal()

#### (h) Stop DMD first · lines 709–712

Make `DMD.Stop();` the first statement:

```csharp
        public void stopEphysLocal()
        {
            DMD.Stop();
            FileNameEnabled = true;
```

#### (i) Finish the report · lines 769–774

In the existing writer cleanup block, insert `DMD.FinishReport();` just after `writeFile = false;`.

```csharp
            if (writeFileStreamEP != null)
            {
                writeFileStreamEP.Close();
                writeFileStreamEP = null;
                writeFile = false;
                DMD.FinishReport();
            }
```

## 5. Revise swimModeSwitch.cs File
Insert the following code after `DTT` is computed and before any if blocks like "if (senderWindow.InstStimParams.clmode == xxxxx){...}":
```csharp
if (DMD.PythonEvaluation)
{
    DMD.Tick(senderWindow.InstStimParams.clmode, DTT);
    return;
}

if (stopEphysAll || !stopwatch.IsRunning)
{
    DMD.Off();
    return;
}

DMD.Tick(senderWindow.InstStimParams.clmode, DTT);
```


## 6. Rebuild

1. Choose **Build → Rebuild Solution**. If `DMDControl` is unresolved, check step 2. If `Json` or `DataMember` is unresolved, check step 3.
2. Check the shared folder in `DMDcontrol.cs` (default `S:\DMD COMMOM`) for `applied roi.json` and `dmd pattern.json`. Close other DMD controllers. Use a fresh controller instance per run.
3. For a bench test, select a save folder, check **Triggered**, then click **Start**. Wait for the current run’s **Drawer USB ready, NI started** message in `%TEMP%\BehaveAndScanSPIM-last-run.txt` before starting imaging. The first camera TTL should clear **Triggered** and check **Save**.
4. With five ROIs, allow at least 110 seconds from the first TTL for the 30-second baseline and three rounds. Stop normally. Check for `res.10chFlt`, `res.10chFlt.dmd.bin`, `res.10chFlt.dmd.csv` and `res.10chFlt.dmd.status.txt` with the same run prefix. The status report counts software acknowledgments. Verify optical output separately.


## 7. Using DMD in swimModeSwitch.cs

The `DMD` object provides methods for controlling ROI stimulation directly
inside individual behavioral assays. Device initialization, ROI loading,
randomization, timing and recording are handled internally.

### 7.1 Register a new assay

Before using DMD in a new assay, register its `clmode` in
`StimEphysOscilloscopeControl.cs`, immediately before `DMD.Begin()`.

```csharp
DMD.RegisterAssay(20261217);
```

Replace `20261217` with your own assay number.

### 7.2 Available methods

| Method | Description |
| --- | --- |
| `DMD.PulseOnce()` | Deliver a single pulse for a specific event. |
| `DMD.Every()` | Deliver single pulses periodically. |
| `DMD.PulseTrain()` | Deliver a hardware-triggered pulse train for a specific event. |
| `DMD.EveryTrain()` | Deliver hardware-triggered pulse trains periodically. |
| `DMD.Off()` | Interrupt the current stimulation. |
| `DMD.Tick()` | Update the controller state and check completed stimulation. |
| `DMD.Stop()` | Terminate the DMD session and release resources. |

### 7.3 Available properties

| Property | Description |
| --- | --- |
| `DMD.Enabled` | Whether the current assay is registered for DMD control. |
| `DMD.Ready` | Whether acquisition and baseline requirements have been satisfied. |
| `DMD.TrainActive` | Whether a hardware pulse train is active. |
| `DMD.BaselineMs` | Baseline duration in milliseconds. Default is 30000. |
| `DMD.Mode` | Control mode. Default is BNC for custom assays. |
| `DMD.PythonEvaluation` | Whether Python controls the evaluation sequence. |
| `DMD.SharedFolder` | Directory containing the shared ROI and calibration files. |

---

### 7.4 Single pulse

```csharp
DMD.PulseOnce(
    eventId: 1,
    durationMs: 500
);
```

Deliver a 500 ms pulse to the next ROI in the randomized sequence.

| Parameter | Description |
| --- | --- |
| `eventId` | Nonnegative integer identifying the stimulation event. |
| `durationMs` | Stimulation duration in milliseconds. |
| `roiId` | Optional ROI identifier. |

Repeated calls with the same most recent `eventId` will not trigger
another pulse. Assign a new event ID for each subsequent stimulation.

For example, deliver one pulse upon entering a target area.

```csharp
if (insideTargetArea && DMD.Ready)
{
    DMD.PulseOnce(eventId: trialNumber, durationMs: 500);
}
```

Here, `insideTargetArea` and `trialNumber` are variables defined by
your own assay.

### 7.5 Periodic stimulation

```csharp
DMD.Every(
    periodMs: 10000,
    onMs: 500
);
```

Deliver a 500 ms pulse approximately every 10 seconds, cycling through
the randomized ROI sequence.

Call this method continuously inside `swimModeSwitch()`.
The controller determines when the next stimulation is due.

| Parameter | Description |
| --- | --- |
| `periodMs` | Minimum scheduling interval between stimulations in milliseconds. |
| `onMs` | Duration of each stimulation in milliseconds. |
| `roiId` | Optional ROI identifier. |

The stimulation duration must satisfy `0 < onMs <= periodMs`.

### 7.6 Single pulse train

```csharp
DMD.PulseTrain(
    roiId: null,
    frequencyHz: 10,
    pulseWidthMs: 20,
    durationMs: 1000,
    eventId: 1
);
```

Deliver a 1-second train containing 10 pulses, each lasting 20 ms,
to the next randomized ROI.

| Parameter | Description |
| --- | --- |
| `roiId` | Target ROI identifier. Use `null` for the next randomized ROI. |
| `frequencyHz` | Pulse frequency in Hz. |
| `pulseWidthMs` | ON duration of each individual pulse in milliseconds. |
| `durationMs` | Total train duration in milliseconds. |
| `eventId` | Unique identifier for the stimulation event. |

Allow the previous stimulation to finish before starting a new train.

### 7.7 Periodic pulse trains

```csharp
DMD.EveryTrain(
    periodMs: 10000,
    frequencyHz: 10,
    pulseWidthMs: 20,
    durationMs: 1000
);
```

Deliver a 1-second, 10 Hz pulse train approximately every 10 seconds.

The following restrictions apply to hardware-triggered trains.

- BNC control mode is required.
- The acquisition sampling rate must be 6000 Hz.
- The frequency must be an integer between 1 and 100 Hz that divides 6000.
- Each cycle must have at least 1 ms ON and 1 ms OFF.
- The train duration must contain an integer number of cycles.
- The maximum train duration is 60 seconds.
- `periodMs` must exceed `durationMs`.

These are software limits. Actual optical performance must be verified
on the microscope.

### 7.8 Stimulating a specific ROI

By default, the controller loads all ROIs from `applied roi.json`,
randomizes their order and cycles through the resulting sequence.

To stimulate a specific ROI, provide its `id` from the JSON file.

```csharp
string targetROI = "74e139c2521a48b38ad5a483db089a7e";

DMD.Every(
    periodMs: 10000,
    onMs: 500,
    roiId: targetROI
);
```

Use the actual ROI identifier from your experiment. The ROI identifier
is different from the displayed ROI number, class ID and stack ID.

### 7.9 Interrupting stimulation

```csharp
DMD.Off();
```

Interrupt the current pulse or pulse train in a custom C# assay.

```csharp
if (insideTargetArea)
{
    DMD.Every(periodMs: 10000, onMs: 500);
}
else
{
    DMD.Off();
}
```

Avoid calling `DMD.Stop()` during normal assay logic because it closes
the entire DMD session. Session termination is already handled by
`stopEphysLocal()`.

### 7.10 Complete example

The following example implements a custom assay that delivers a 500 ms
pulse approximately every 10 seconds after the initial baseline.

```csharp
if (senderWindow.InstStimParams.clmode == 20261217)
{
    if (!DMD.Ready) return;

    DMD.Every(
        periodMs: 10000,
        onMs: 500
    );

    return;
}
```

For periodic 10 Hz stimulation, replace `DMD.Every()` with:

```csharp
DMD.EveryTrain(
    periodMs: 10000,
    frequencyHz: 10,
    pulseWidthMs: 20,
    durationMs: 1000
);
```

### 7.11 Important notes

- Keep the existing `DMD.Tick()` call before individual assay branches.
- Register each new DMD assay before acquisition starts.
- The default baseline is 30 seconds.
- All time parameters use milliseconds unless otherwise specified.
- Stimulation events and ROI information are recorded automatically.
- Avoid using `Thread.Sleep()` inside `swimModeSwitch()`.
- Avoid issuing multiple stimulation methods simultaneously.
- Hardware pulse trains require BNC mode.
- Custom single-pulse assays support both USB and BNC modes.
