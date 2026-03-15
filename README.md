# Unity-PolarH10

Stream heart rate, ECG, and accelerometer data from a Polar H10 chest strap directly inside the Unity Editor. No play mode required. Records to CSV for offline analysis.

Built on top of [BLE4Unity](https://github.com/andreiavalente/BLE4Unity). Tested on Unity 6.0 (Windows).

## Quick start

### Option A: Import the Unity package

1. Download `Unity-PolarH10.unitypackage` from the `unity/` folder (or from Releases)
2. In Unity, go to **Assets → Import Package → Custom Package...** and select it
3. Import all files — they'll be placed in `Assets/Unity-PolarH10/`
4. Go to **Tools → Polar H10 Stream** to open the Editor window

### Option B: Copy files manually

1. Create a folder `Assets/Unity-PolarH10/` in your Unity project
2. Copy these files from the `unity/` folder into it:
   - `BLE4Unity.dll`
   - `BLE4Unity.cs`
   - `PolarDecoder.cs`
   - `PolarStreamWindow.cs`
   - `polar_logo.png`
3. Click on `BLE4Unity.dll` in Unity's Project panel → in the Inspector, under Platform settings, make sure only **x86_64** is checked → click **Apply**
4. Go to **Tools → Polar H10 Stream**

## How to use

### 1. Scan

Open **Tools → Polar H10 Stream**. Set your output folder and file prefix, then click **Scan for Polar Devices**. The window will scan up to 3 times automatically. Make sure your Polar H10 is worn and the electrodes are moist.

![Scanning for devices](screenshots/scanning.png)

### 2. Connect

Select your device from the list and click **Connect & Stream**. The window subscribes to Heart Rate and PMD (ECG + ACC) services, then starts the data streams. This takes a few seconds.

![Device found](screenshots/device_list.png)

### 3. Record

Once connected, recording starts automatically. You'll see real-time heart rate, HRV (RMSSD), ECG waveform, and 3-axis accelerometer data. CSV files are written continuously to your output folder.

![Recording with live graphs](screenshots/recording.png)

Press **Stop Recording** to pause CSV writing — data keeps flowing in the background but isn't saved or displayed. Press **Start Recording** again to open fresh CSV files with a new timestamp.

Click **Disconnect from Polar** when you're done. The BLE connection slot is freed immediately and the device is rediscoverable without toggling Bluetooth.

## Data streams

| Stream | Rate | Characteristic |
|--------|------|----------------|
| Heart Rate | ~1 Hz | Standard BLE HR Measurement (0x2A37) |
| ECG | 130 Hz | Polar PMD Data (73 samples per frame, 24-bit signed microvolts) |
| Accelerometer | 200 Hz | Polar PMD Data (16-bit signed XYZ milli-G) |

HRV is computed as RMSSD from RR intervals with IQR-based outlier filtering.

## CSV output

Each recording session creates three files in your output folder:

| File | Headers |
|------|---------|
| `<prefix>_<timestamp>_HR.csv` | `Timestamp,HeartRate_bpm,RMSSD_ms,RR_Intervals_ms` |
| `<prefix>_<timestamp>_ECG.csv` | `Timestamp,SampleIndex,Microvolts` |
| `<prefix>_<timestamp>_ACC.csv` | `Timestamp,SampleIndex,X_mG,Y_mG,Z_mG` |

The output folder defaults to `PolarData/` at the project root (outside `Assets/` to avoid Unity reimport overhead). You can change it in the Output Settings panel.

## Play mode automation

Two toggles appear in the connected state:

- **Auto-start (Play mode)** — begins recording CSV when entering Play mode
- **Auto-stop (Play mode)** — stops recording CSV when exiting Play mode

This lets you synchronize physiological data capture with your Unity application without manual intervention.

## File overview

| File | Purpose |
|------|---------|
| `BLE4Unity.dll` | Native Windows BLE DLL (prebuilt x86_64) |
| `BLE4Unity.cs` | P/Invoke wrapper — static class with all DLL imports and helpers |
| `PolarDecoder.cs` | Decodes raw BLE bytes into HR, ECG, and ACC packets. Contains all Polar H10 UUIDs and command bytes |
| `PolarStreamWindow.cs` | The Editor window — scan, connect, record, graph, disconnect |
| `polar_logo.png` | Logo displayed in the Editor window header |

## Troubleshooting

If connection fails, the Editor window shows a troubleshooting panel:

1. **Wet the electrode pads** — moisture is needed for skin contact
2. **Check sensor snaps** — both sides must be snapped firmly onto the strap
3. **Reset PC Bluetooth** — toggle off/on in Windows Settings to clear stale BLE caches
4. **Remove battery briefly** — pop the cover, remove battery for 10 seconds, reinsert
5. **Close other Polar apps** — the H10 supports limited simultaneous connections
6. **Enable Editor Auto Refresh** — Edit → Preferences → General → Auto Refresh
7. **Move closer** — BLE range is 5–10m

## Requirements

- Unity 6.0 or later (tested on 6.0)
- Windows 10 or 11
- A Bluetooth Low Energy adapter
- A Polar H10 chest strap

## License

MIT
