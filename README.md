# Add DMD control to BehaveAndScanSPIM

Use this guide with the **10-channel** version of `StimAndSwim/StimEphysOscilloscopeControl.cs` and the Python evaluation package. Keep your lab’s controller, camera triggers and custom assays. Back up your project before editing.

**Already using the attached `StimEphysOscilloscopeControl(2).cs`?** Complete sections 1–3, then change **(a)** and add **(b1), (e) and (g1)**. The other calls are already present. Check their positions once. Adding them twice can start or save a session twice.

## 1. Copy the files

Extract the DMD package. Open your own project’s `StimAndSwim` folder, the one containing `swimModeSwitch.cs`. Copy individual files into it so you don’t create a nested `StimAndSwim/StimAndSwim` folder.

| File | What to do |
| --- | --- |
| `DMDcontrol.cs` | Copy the class here. Keep only one compiled copy. |
| `dmd_drawer.py` | Copy the Python worker here for the single-pulse test. If distributing the executable separately, put the worker beside the EXE too. |
| `dmd_bridge.py` | Keep the existing copy for legacy modes and hardware trains. |
| `swimModeSwitch.cs` | Keep your custom assays. Merge the test branch in section 5 if needed. |
| `StimEphysOscilloscopeControl.cs` | Edit your existing file in section 4. The attached `(2)` file is a reference copy. |

## 2. Add DMDcontrol.cs to the project

1. Open the solution (`.sln`) in Visual Studio. Choose **View → Solution Explorer**.
2. Expand the solution. Right-click **StimAndSwim** under the **BehaveAndScanSPIM** C# project. If the folder is absent, right-click the C# project itself. Adding a file at the solution level alone leaves it outside the build.
3. Select **Add → Existing Item…** (`Shift+Alt+A`), select `StimAndSwim\DMDcontrol.cs`, then click **Add**. If it is already listed, skip this step.
4. Select `DMDcontrol.cs`, press **F4**, and verify **Build Action → Compile**. The Python files run separately.

## 3. Add the Visual Studio references

### Fix CS0234 for Json, DataContract or DataMember

1. In **Solution Explorer**, expand **BehaveAndScanSPIM** and right-click **References → Add Reference…**.
2. In **Reference Manager**, select **Assemblies → Framework** on the left.
3. Search for `System.Runtime.Serialization`. **Check the box** beside **System.Runtime.Serialization**, then click **OK**.
4. Expand **References** and confirm that `System.Runtime.Serialization` appears without a warning icon. Choose **Build → Rebuild Solution**.

This single .NET Framework assembly provides `System.Runtime.Serialization.Json`, `DataContract` and `DataMember`. The `using` lines are already in `DMDcontrol.cs`. Adding another `using` or installing Newtonsoft.Json won’t resolve a missing assembly reference.

### Check National Instruments DAQmx

The existing controller uses NI-DAQmx. If it already builds and **NationalInstruments.DAQmx** appears without a warning, leave it in place.

- For **CS0246** on `NationalInstruments`, right-click **References → Add Reference… → Browse → Browse…** and select `NationalInstruments.DAQmx.dll`. Add the matching `NationalInstruments.Common.dll` if required. Use the same NI release and architecture for both.
- On our **x86** behavior PC, look under `C:\Program Files (x86)\National Instruments\MeasurementStudioVS2012\DotNET\Assemblies\Current\`. Other installations may use a different folder. The separate `Assemblies (64-bit)` directory is for x64.
- If Visual Studio says the reference **already exists**, cancel. Check **References → NationalInstruments.DAQmx → Properties → Path**. Replace the existing reference only if it is broken or points to the wrong architecture.

Keep the working **x86** C# configuration. Set the Windows user environment variable `DMD_PYTHON` to the full path of the **64-bit** Python executable with NumPy and Pillow. Restart Visual Studio after changing it. In a new PowerShell window, verify that this prints `64` and the expected path.

```powershell
& $env:DMD_PYTHON -c "import sys, struct, numpy, PIL; print(struct.calcsize('P') * 8, sys.executable)"
```

## 4. Edit StimEphysOscilloscopeControl.cs

Line numbers refer to the unedited attachment. Use **Ctrl+F** for the quoted names as line numbers shift. Keep the existing `using System;` and `using System.IO;` at the top.

### (a) Add the DMD object and recording helper · lines 251–269

Inside `public partial class StimEphysOscilloscopeControl`, immediately before `public struct StimState`, insert the following block once. If it is already present, change **both** occurrences of `res.16chFlt` on line 259 to `res.10chFlt`.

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
```

### StartEphys(object sender)

#### (b) Begin the session · lines 292–298

Insert the `DMD.Begin` call between the two existing lines. Keep any unrelated setup in place.

```csharp
            senderWindow = (Window1)sender;

            DMD.Begin(senderWindow.InstStimParams.clmode, senderWindow.triggerStart, sampleRate,
                senderWindow.fileNameEP, message => senderWindow.Dispatcher.BeginInvoke(
                    new Action(() => System.Windows.MessageBox.Show(message, "DMD error"))));

            reset_switchDisp();
```

#### (b1) Call the recording helper · lines 326–356

**Required even if (a) is already present.** The attached code still opens the behavior file directly. For a DMD run, `senderWindow.fileNameEP` must contain a **folder path**, for example `D:\Data\Fish01\Run01`. The helper creates `res.10chFlt` there and chooses `-1res.10chFlt`, `-2res.10chFlt`, etc. for later runs.

Immediately after `writeFileStreamEP = null;`, replace **only** the line `if (senderWindow.fileNameEP != null)` with these lines.

```csharp
            if (DMD.Enabled)
            {
                OpenRecordingFiles(senderWindow.fileNameEP);
            }
            else if (senderWindow.fileNameEP != null)
```

Keep the original opening brace and the entire file-writing block below it. It now belongs to the `else if`, preserving the original filename behavior for other assays. If your UI supplies a filename prefix, update the DMD input to supply a folder before running.

#### (c) and (d) Start acquisition in order · lines 380–383

Put **(c)** `DMD.StartFeedback();` immediately before the NI task starts and **(d)** `DMD.AcquisitionStarted();` immediately before the first `stopwatch.Start();` in this method. The four lines should read as follows.

```csharp
            DMD.StartFeedback();
            EphysInputTask.Start();
            DMD.AcquisitionStarted();
            stopwatch.Start();
```

### EphysInputRead()

#### (e) Register each incoming block · line 415

Add the second line immediately after reading the 100 samples, before reading the IR camera counter. Run it on every block, including blocks before the first TTL.

```csharp
                readData = EphysReader.ReadMultiSample(100);
                DMD.ReadBlock(readData.GetLength(1));
```

#### (f) Record the camera trigger · line 435

Inside the `ttt` loop, replace `if (greenTrig || redTrig) { triggerGo = true; break; }` with the following block. Keep both camera threshold checks and the existing checkbox updates.

```csharp
                        if (greenTrig || redTrig)
                        {
                            DMD.CameraStarted(ttt);
                            triggerGo = true;
                            break;
                        }
```

#### (g) Decide whether to save · line 482

Replace `if (senderWindow.writeOnEP && writeFileStreamEP != null)` with the following condition. Leave its body in place. Keep the separate `bool writingActive` line near line 597 for the IR camera.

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

This sends the acquisition clock to Python. Calling it inside the loop would save the same block repeatedly. Keep all ten existing writes in their original order.

### stopEphysLocal()

#### (h) Stop DMD first · lines 709–712

Make `DMD.Stop();` the first statement, before NI resources are released. Keep the rest of the method.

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

## 5. Check the assay and build

For the Python single-pulse test, select `clmode = 20261214` and leave `UseTestTrains = false`. If your own `swimModeSwitch()` lacks this branch, insert it **after** the two branches that assign `DTT` and **before** any existing `DMD.Off()`, `DMD.Every()` or assay-specific logic. Python schedules the test pulses.

```csharp
            if (DMD.PythonEvaluation)
            {
                DMD.Tick(senderWindow.InstStimParams.clmode, DTT);
                return;
            }
```

1. Choose **Build → Rebuild Solution**. If `DMDControl` is unresolved, check step 2. If `Json` or `DataMember` is unresolved, check step 3.
2. Check the shared folder in `DMDcontrol.cs` (default `S:\DMD COMMOM`) for `applied roi.json` and `dmd pattern.json`. Close other DMD controllers. Use a fresh controller instance per run.
3. For a bench test, select a save folder, check **Triggered**, then click **Start**. Wait for the current run’s **Drawer USB ready, NI started** message in `%TEMP%\BehaveAndScanSPIM-last-run.txt` before starting imaging. The first camera TTL should clear **Triggered** and check **Save**.
4. With five ROIs, allow at least 110 seconds from the first TTL for the 30-second baseline and three rounds. Stop normally. Check for `res.10chFlt`, `res.10chFlt.dmd.bin`, `res.10chFlt.dmd.csv` and `res.10chFlt.dmd.status.txt` with the same run prefix. The status report counts software acknowledgments. Verify optical output separately.

> **Camera TTL analysis:** This controller saves 10 float32 values per sample (40 bytes). Green AI2 and red AI3 are columns 3 and 4 (zero-based indices 2 and 3). Drawer v1.2.12’s default C# Test camera reader expects 28 values and different TTL columns. Use a reader configured for this 10-channel layout before relying on automatic alignment. Renaming the file cannot convert its contents.
