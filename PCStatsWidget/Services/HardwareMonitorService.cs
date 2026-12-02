using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32.SafeHandles;

namespace PCStatsWidget.Services;

public sealed class HardwareSnapshot
{
    public string CpuName { get; set; } = "CPU";
    public float CpuUsage { get; set; }
    public float? CpuTemp { get; set; }

    public string GpuName { get; set; } = "GPU";
    public float GpuUsage { get; set; }
    public float? GpuTemp { get; set; }

    public int FanRpm { get; set; }
    public float? FanControlPercent { get; set; }
    public string FanDisplayText { get; set; } = "0 RPM";
}

public sealed class HardwareMonitorService : IDisposable
{
    // HP BIOS WMI Constants (OMEN / Victus)
    private const uint HP_WMI_GM_COMMAND = 0x00020008;
    private const uint HP_CMD_GET_FAN_SPEED_V1 = 0x11; // 17: Fan 1 & Fan 2 RPM (/100)
    private const uint HP_CMD_GET_FAN_LEVEL_V2 = 0x2D; // 45: GetFanLevel -> Fan 1 & Fan 2 RPM (/100)
    private static readonly byte[] HpSecuSign = new byte[] { 0x53, 0x45, 0x43, 0x55 }; // "SECU"

    // HP Signed Kernel Driver (WHQL / HVCI-compatible MSR reader: \\.\HpReadHWData)
    private const uint IOCTL_HPREADHWDATA_MSR = 0x9C412408;
    private const ulong MSR_IA32_TEMPERATURE_TARGET = 0x1A2;
    private const ulong MSR_IA32_THERM_STATUS = 0x19C;
    private const ulong MSR_IA32_PACKAGE_THERM_STATUS = 0x1B1;

    private readonly Computer _computer;
    private readonly UpdateVisitor _updateVisitor = new UpdateVisitor();

    // Native PDH Query (Language-independent Windows Task Manager "% Processor Utility")
    private IntPtr _pdhQuery = IntPtr.Zero;
    private IntPtr _pdhCpuCounter = IntPtr.Zero;
    private bool _pdhReady;

    // Signed HpReadHWData MSR Handle (works even when Windows 11 HVCI blocks WinRing0)
    private SafeFileHandle? _hpMsrDriverHandle;
    private Mutex? _pciMutex;
    private bool _hpDriverChecked;
    private bool _isIntelCpu = true;
    private int _intelTjMax = 100;

    // Cached HP BIOS WMI objects for low-overhead fan polling
    private ManagementObject? _hpBiosInstance;
    private ManagementClass? _hpDataInClass;
    private bool _hpWmiUnsupported;

    // Win32 GetSystemTimes fallback for CPU usage
    private ulong _lastIdleTime;
    private ulong _lastKernelTime;
    private ulong _lastUserTime;
    private float _lastValidCpuUsage;

    public bool IsAdministrator { get; }

    public HardwareMonitorService()
    {
        IsAdministrator = CheckIsAdministrator();

        InitPdhCpuCounter();
        InitHpSignedMsrDriver();

        _computer = new Computer
        {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMotherboardEnabled = true,
            IsControllerEnabled = true
        };

        try
        {
            _computer.Open();
        }
        catch
        {
            // HVCI açık sistemlerde WinRing0 engellenirse diğer imzalı kanallarla devam et
        }

        UpdateWin32CpuUsage();
    }

    public static bool CheckIsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private void InitPdhCpuCounter()
    {
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _pdhQuery) == 0 && _pdhQuery != IntPtr.Zero)
            {
                // PdhAddEnglishCounterW dil bağımsızdır (Türkçe/İngilizce tüm Windows'larda Görev Yöneticisi değerini verir)
                uint status = PdhAddEnglishCounterW(
                    _pdhQuery,
                    @"\Processor Information(_Total)\% Processor Utility",
                    IntPtr.Zero,
                    out _pdhCpuCounter);

                if (status != 0)
                {
                    status = PdhAddEnglishCounterW(
                        _pdhQuery,
                        @"\Processor(_Total)\% Processor Time",
                        IntPtr.Zero,
                        out _pdhCpuCounter);
                }

                if (status == 0 && _pdhCpuCounter != IntPtr.Zero)
                {
                    PdhCollectQueryData(_pdhQuery);
                    _pdhReady = true;
                }
            }
        }
        catch
        {
            _pdhReady = false;
        }
    }

    private void InitHpSignedMsrDriver()
    {
        if (_hpDriverChecked) return;
        _hpDriverChecked = true;

        try
        {
            try
            {
                _pciMutex = new Mutex(false, @"Global\Access_PCI");
            }
            catch
            {
                // Global mutex başka izinle açılmışsa OpenExisting dene
                try { _pciMutex = Mutex.OpenExisting(@"Global\Access_PCI"); } catch { _pciMutex = null; }
            }

            IntPtr rawHandle = CreateFileW(
                @"\\.\HpReadHWData",
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);

            if (rawHandle != IntPtr.Zero && rawHandle != new IntPtr(-1))
            {
                _hpMsrDriverHandle = new SafeFileHandle(rawHandle, ownsHandle: true);

                // TjMax değerini bir kez MSR 0x1A2'den oku (örn. Intel i5-13500H için 100°C)
                if (TryReadMsrViaHpDriver(MSR_IA32_TEMPERATURE_TARGET, out uint eax, out _))
                {
                    int tj = (int)((eax >> 16) & 0xFFu);
                    if (tj is >= 75 and <= 120)
                    {
                        _intelTjMax = tj;
                    }
                }
            }
        }
        catch
        {
            _hpMsrDriverHandle = null;
        }
    }

    private bool TryReadMsrViaHpDriver(ulong msrIndex, out uint eax, out uint edx)
    {
        eax = 0;
        edx = 0;

        if (_hpMsrDriverHandle == null || _hpMsrDriverHandle.IsInvalid || _hpMsrDriverHandle.IsClosed)
            return false;

        bool mutexTaken = false;
        try
        {
            if (_pciMutex != null)
            {
                try
                {
                    mutexTaken = _pciMutex.WaitOne(200);
                }
                catch (AbandonedMutexException)
                {
                    mutexTaken = true;
                }
            }

            ulong inputIndex = msrIndex;
            ulong outputValue = 0;

            bool ok = DeviceIoControl(
                _hpMsrDriverHandle,
                IOCTL_HPREADHWDATA_MSR,
                ref inputIndex,
                sizeof(ulong),
                out outputValue,
                sizeof(ulong),
                out uint bytesReturned,
                IntPtr.Zero);

            if (ok && bytesReturned >= sizeof(ulong))
            {
                eax = (uint)(outputValue & 0xFFFFFFFFUL);
                edx = (uint)(outputValue >> 32);
                return true;
            }
        }
        catch
        {
            // Sürücü okuma hatası
        }
        finally
        {
            if (mutexTaken && _pciMutex != null)
            {
                try { _pciMutex.ReleaseMutex(); } catch { }
            }
        }

        return false;
    }

    private float? ReadIntelCpuTempViaSignedDriver()
    {
        if (!_isIntelCpu || _hpMsrDriverHandle == null || _hpMsrDriverHandle.IsInvalid)
            return null;

        // 1. Öncelik: IA32_PACKAGE_THERM_STATUS (0x1B1) -> Tüm CPU paketinin gerçek silikon sıcaklığı
        if (TryReadMsrViaHpDriver(MSR_IA32_PACKAGE_THERM_STATUS, out uint pkgEax, out _))
        {
            // Bit 31: Reading Valid
            if ((pkgEax & 0x80000000u) != 0)
            {
                int digitalReadout = (int)((pkgEax >> 16) & 0x7Fu);
                float temp = _intelTjMax - digitalReadout;
                if (temp is >= 15f and <= 115f)
                {
                    return temp;
                }
            }
        }

        // 2. Öncelik: IA32_THERM_STATUS (0x19C) -> Çekirdek sıcaklığı
        if (TryReadMsrViaHpDriver(MSR_IA32_THERM_STATUS, out uint coreEax, out _))
        {
            if ((coreEax & 0x80000000u) != 0)
            {
                int digitalReadout = (int)((coreEax >> 16) & 0x7Fu);
                float temp = _intelTjMax - digitalReadout;
                if (temp is >= 15f and <= 115f)
                {
                    return temp;
                }
            }
        }

        return null;
    }

    public HardwareSnapshot ReadSnapshot()
    {
        var snapshot = new HardwareSnapshot();

        float? lhmCpuLoad = null;
        float? lhmCpuTemp = null;
        float? mbCpuTemp = null;

        float? dGpuLoad = null;
        float? dGpuTemp = null;
        float? dGpuHotSpot = null;
        string? dGpuName = null;

        float? iGpuLoad = null;
        float? iGpuTemp = null;
        string? iGpuName = null;

        int maxFanRpm = 0;
        float? maxFanControl = null;

        try
        {
            _computer.Accept(_updateVisitor);

            foreach (IHardware hardware in _computer.Hardware)
            {
                switch (hardware.HardwareType)
                {
                    case HardwareType.Cpu:
                        _isIntelCpu = !hardware.Name.Contains("AMD", StringComparison.OrdinalIgnoreCase);
                        snapshot.CpuName = CleanHardwareName(hardware.Name);
                        ReadCpuSensors(hardware, ref lhmCpuLoad, ref lhmCpuTemp, ref maxFanRpm, ref maxFanControl);
                        break;

                    case HardwareType.GpuNvidia:
                    case HardwareType.GpuAmd:
                        dGpuName = CleanHardwareName(hardware.Name);
                        ReadGpuSensors(hardware, ref dGpuLoad, ref dGpuTemp, ref dGpuHotSpot, ref maxFanRpm, ref maxFanControl);
                        break;

                    case HardwareType.GpuIntel:
                        iGpuName = CleanHardwareName(hardware.Name);
                        float? dummyHotSpot = null;
                        ReadGpuSensors(hardware, ref iGpuLoad, ref iGpuTemp, ref dummyHotSpot, ref maxFanRpm, ref maxFanControl);
                        break;

                    default:
                        ReadMotherboardAndFanSensors(hardware, ref mbCpuTemp, ref maxFanRpm, ref maxFanControl);
                        break;
                }
            }
        }
        catch
        {
            // Sensör hatası olursa yedeklere geç
        }

        // 1. CPU Kullanım Yüzdesi (PDH % Processor Utility -> Win32 GetSystemTimes -> LHM)
        float win32Cpu = UpdateWin32CpuUsage();
        float? pdhCpu = ReadPdhCpuUsage();

        if (pdhCpu.HasValue)
        {
            snapshot.CpuUsage = pdhCpu.Value;
        }
        else if (lhmCpuLoad.HasValue && lhmCpuLoad.Value >= 0f)
        {
            snapshot.CpuUsage = Math.Clamp(lhmCpuLoad.Value, 0f, 100f);
        }
        else
        {
            snapshot.CpuUsage = win32Cpu;
        }

        _lastValidCpuUsage = snapshot.CpuUsage;

        // 2. GPU Kullanımı ve Sıcaklığı (Harici GPU varsa öncelikli)
        if (dGpuName != null)
        {
            snapshot.GpuName = dGpuName;
            float activeGpuLoad = dGpuLoad ?? 0f;
            if (activeGpuLoad < 1f && iGpuLoad is > 1f)
            {
                activeGpuLoad = iGpuLoad.Value;
            }
            snapshot.GpuUsage = activeGpuLoad;
            snapshot.GpuTemp = dGpuTemp ?? dGpuHotSpot;
        }
        else if (iGpuName != null)
        {
            snapshot.GpuName = iGpuName;
            snapshot.GpuUsage = iGpuLoad ?? 0f;
            snapshot.GpuTemp = iGpuTemp;
        }

        // 3. CPU Sıcaklığı (LHM MSR -> İmzalı HpReadHWData MSR -> Anakart SuperIO -> ACPI ThermalZone)
        float? signedMsrCpuTemp = null;
        if (lhmCpuTemp is not (> 20f and < 115f))
        {
            signedMsrCpuTemp = ReadIntelCpuTempViaSignedDriver();
        }

        if (lhmCpuTemp is > 20f and < 115f)
        {
            snapshot.CpuTemp = lhmCpuTemp.Value;
        }
        else if (signedMsrCpuTemp is > 20f and < 115f)
        {
            snapshot.CpuTemp = signedMsrCpuTemp.Value;
        }
        else if (mbCpuTemp is > 20f and < 115f)
        {
            snapshot.CpuTemp = mbCpuTemp.Value;
        }
        else
        {
            snapshot.CpuTemp = ReadAcpiThermalZoneTemp();
        }

        // 4. Fan Hızı (HP BIOS WMI Gerçek Fan RPM -> LHM Anakart/GPU Fan RPM -> LHM Fan Control %)
        ReadHpVictusBiosFans(out int hpFan1Rpm, out int hpFan2Rpm);

        if (hpFan1Rpm > 0 || hpFan2Rpm > 0)
        {
            int peakHpFan = Math.Max(hpFan1Rpm, hpFan2Rpm);
            snapshot.FanRpm = peakHpFan;
            snapshot.FanControlPercent = Math.Clamp((peakHpFan / 5300f) * 100f, 0f, 100f);

            if (hpFan1Rpm > 0 && hpFan2Rpm > 0 && Math.Abs(hpFan1Rpm - hpFan2Rpm) >= 100)
            {
                snapshot.FanDisplayText = $"{hpFan1Rpm} / {hpFan2Rpm} RPM";
            }
            else
            {
                snapshot.FanDisplayText = $"{peakHpFan} RPM";
            }
        }
        else if (maxFanRpm > 0)
        {
            snapshot.FanRpm = maxFanRpm;
            snapshot.FanControlPercent = maxFanControl ?? Math.Clamp((maxFanRpm / 4800f) * 100f, 0f, 100f);
            snapshot.FanDisplayText = $"{maxFanRpm} RPM";
        }
        else if (maxFanControl is > 0f)
        {
            snapshot.FanRpm = (int)Math.Round(maxFanControl.Value * 45f);
            snapshot.FanControlPercent = maxFanControl.Value;
            snapshot.FanDisplayText = $"%{maxFanControl.Value:F0} Hız";
        }
        else
        {
            snapshot.FanRpm = 0;
            snapshot.FanControlPercent = 0f;
            snapshot.FanDisplayText = "0 RPM";
        }

        return snapshot;
    }

    private float? ReadPdhCpuUsage()
    {
        if (!_pdhReady || _pdhQuery == IntPtr.Zero || _pdhCpuCounter == IntPtr.Zero)
            return null;

        try
        {
            if (PdhCollectQueryData(_pdhQuery) == 0)
            {
                uint status = PdhGetFormattedCounterValue(_pdhCpuCounter, PDH_FMT_DOUBLE, out _, out PDH_FMT_COUNTERVALUE val);
                if (status == 0 && val.CStatus == 0 && !double.IsNaN(val.doubleValue))
                {
                    return (float)Math.Clamp(val.doubleValue, 0.0, 100.0);
                }
            }
        }
        catch
        {
            // PDH okunamazsa yedeklere geç
        }

        return null;
    }

    private void ReadHpVictusBiosFans(out int fan1Rpm, out int fan2Rpm)
    {
        fan1Rpm = 0;
        fan2Rpm = 0;

        if (_hpWmiUnsupported) return;

        try
        {
            if (_hpBiosInstance == null || _hpDataInClass == null)
            {
                var scope = new ManagementScope(@"\\.\root\wmi");
                scope.Connect();

                using var biosMethodsClass = new ManagementClass(scope, new ManagementPath("hpqBIntM"), null);
                _hpDataInClass = new ManagementClass(scope, new ManagementPath("hpqBDataIn"), null);

                using ManagementObjectCollection instances = biosMethodsClass.GetInstances();
                foreach (ManagementObject obj in instances)
                {
                    _hpBiosInstance = obj;
                    break;
                }

                if (_hpBiosInstance == null)
                {
                    _hpWmiUnsupported = true;
                    return;
                }
            }

            // CommandType = 45 (0x2D - GetFanLevel: 100 RPM birimiyle Fan 1 ve Fan 2)
            byte[]? fanData = InvokeHpBiosMethod(_hpBiosInstance, _hpDataInClass, HP_WMI_GM_COMMAND, HP_CMD_GET_FAN_LEVEL_V2, new byte[4], "hpqBIOSInt128");
            if (fanData != null && fanData.Length >= 2)
            {
                int f1 = fanData[0];
                int f2 = fanData[1];

                if (f1 is > 0 and <= 90) fan1Rpm = f1 * 100;
                if (f2 is > 0 and <= 90) fan2Rpm = f2 * 100;
            }

            // Yedek eski nesil CommandType = 17 (0x11)
            if (fan1Rpm == 0 && fan2Rpm == 0)
            {
                byte[]? fanV1 = InvokeHpBiosMethod(_hpBiosInstance, _hpDataInClass, HP_WMI_GM_COMMAND, HP_CMD_GET_FAN_SPEED_V1, new byte[4], "hpqBIOSInt128");
                if (fanV1 != null && fanV1.Length >= 2)
                {
                    if (fanV1[0] is > 0 and <= 90) fan1Rpm = fanV1[0] * 100;
                    if (fanV1[1] is > 0 and <= 90) fan2Rpm = fanV1[1] * 100;
                }
            }
        }
        catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.InvalidClass || ex.ErrorCode == ManagementStatus.InvalidNamespace)
        {
            // HP dışındaki bir bilgisayarda çalışıyorsa tekrar WMI sorgulama
            _hpWmiUnsupported = true;
        }
        catch
        {
            _hpBiosInstance?.Dispose();
            _hpDataInClass?.Dispose();
            _hpBiosInstance = null;
            _hpDataInClass = null;
        }
    }

    private static byte[]? InvokeHpBiosMethod(
        ManagementObject biosInstance,
        ManagementClass dataInClass,
        uint command,
        uint commandType,
        byte[] inputPayload,
        string methodName)
    {
        try
        {
            using ManagementBaseObject dataIn = dataInClass.CreateInstance();
            dataIn["Sign"] = HpSecuSign;
            dataIn["Command"] = command;
            dataIn["CommandType"] = commandType;
            dataIn["Size"] = (uint)inputPayload.Length;
            dataIn["hpqBData"] = inputPayload;

            using ManagementBaseObject inParams = biosInstance.GetMethodParameters(methodName);
            inParams["InData"] = dataIn;

            using ManagementBaseObject? outParams = biosInstance.InvokeMethod(methodName, inParams, null);
            if (outParams?["OutData"] is ManagementBaseObject outData)
            {
                if (outData["rwReturnCode"] is uint rc && rc != 0)
                    return null;

                if (outData["Data"] is byte[] dataBytes && dataBytes.Length > 0)
                    return dataBytes;
            }
        }
        catch
        {
            // Hata durumunda null dön
        }

        return null;
    }

    private static float? ReadAcpiThermalZoneTemp()
    {
        float? bestTemp = null;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"\\.\root\wmi",
                "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");

            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["CurrentTemperature"] is uint raw && raw > 2932)
                {
                    float celsius = (raw / 10f) - 273.15f;
                    if (celsius is > 20f and < 115f && (!bestTemp.HasValue || celsius > bestTemp.Value))
                    {
                        bestTemp = celsius;
                    }
                }
            }
        }
        catch
        {
            // MSAcpi desteklenmiyorsa CIMV2'ye geç
        }

        if (bestTemp.HasValue) return bestTemp;

        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"\\.\root\CIMV2",
                "SELECT HighPrecisionTemperature, Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation");

            foreach (ManagementObject obj in searcher.Get())
            {
                if (obj["HighPrecisionTemperature"] is uint hpTemp && hpTemp > 2932)
                {
                    float celsius = (hpTemp / 10f) - 273.15f;
                    if (celsius is > 20f and < 115f && (!bestTemp.HasValue || celsius > bestTemp.Value))
                    {
                        bestTemp = celsius;
                    }
                }
                else if (obj["Temperature"] is uint temp && temp > 293)
                {
                    float celsius = temp - 273.15f;
                    if (celsius is > 20f and < 115f && (!bestTemp.HasValue || celsius > bestTemp.Value))
                    {
                        bestTemp = celsius;
                    }
                }
            }
        }
        catch
        {
            // WMI okunamazsa null dön
        }

        return bestTemp;
    }

    private static void ReadCpuSensors(
        IHardware cpu,
        ref float? cpuLoad,
        ref float? cpuTemp,
        ref int maxFanRpm,
        ref float? maxFanControl)
    {
        float? fallbackCoreTemp = null;

        foreach (ISensor sensor in cpu.Sensors)
        {
            if (sensor.Value == null) continue;
            float val = sensor.Value.Value;

            if (sensor.SensorType == SensorType.Load)
            {
                if (sensor.Name.Contains("Total", StringComparison.OrdinalIgnoreCase))
                {
                    cpuLoad = Math.Clamp(val, 0f, 100f);
                }
            }
            else if (sensor.SensorType == SensorType.Temperature && val is > 20f and < 120f)
            {
                if (sensor.Name.Contains("Distance", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                    sensor.Name.Contains("Tctl", StringComparison.OrdinalIgnoreCase) ||
                    sensor.Name.Contains("Core Max", StringComparison.OrdinalIgnoreCase))
                {
                    cpuTemp = val;
                }
                else if (fallbackCoreTemp == null || val > fallbackCoreTemp.Value)
                {
                    fallbackCoreTemp = val;
                }
            }
            else if (sensor.SensorType == SensorType.Fan && val > maxFanRpm)
            {
                maxFanRpm = (int)Math.Round(val);
            }
            else if (sensor.SensorType == SensorType.Control && (maxFanControl == null || val > maxFanControl.Value))
            {
                maxFanControl = Math.Clamp(val, 0f, 100f);
            }
        }

        cpuTemp ??= fallbackCoreTemp;
    }

    private static void ReadGpuSensors(
        IHardware gpu,
        ref float? gpuLoad,
        ref float? gpuTemp,
        ref float? gpuHotSpot,
        ref int maxFanRpm,
        ref float? maxFanControl)
    {
        float? d3dLoad = null;
        float? fallbackTemp = null;

        foreach (ISensor sensor in gpu.Sensors)
        {
            if (sensor.Value == null) continue;
            float val = sensor.Value.Value;

            if (sensor.SensorType == SensorType.Load)
            {
                if (sensor.Name.Contains("GPU Core", StringComparison.OrdinalIgnoreCase))
                {
                    gpuLoad = Math.Clamp(val, 0f, 100f);
                }
                else if (sensor.Name.Contains("D3D 3D", StringComparison.OrdinalIgnoreCase))
                {
                    if (d3dLoad == null || val > d3dLoad.Value)
                        d3dLoad = Math.Clamp(val, 0f, 100f);
                }
            }
            else if (sensor.SensorType == SensorType.Temperature && val is > 15f and < 125f)
            {
                if (sensor.Name.Contains("GPU Core", StringComparison.OrdinalIgnoreCase))
                {
                    gpuTemp = val;
                }
                else if (sensor.Name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase))
                {
                    gpuHotSpot = val;
                }
                else if (fallbackTemp == null)
                {
                    fallbackTemp = val;
                }
            }
            else if (sensor.SensorType == SensorType.Fan && val > maxFanRpm)
            {
                maxFanRpm = (int)Math.Round(val);
            }
            else if (sensor.SensorType == SensorType.Control && (maxFanControl == null || val > maxFanControl.Value))
            {
                maxFanControl = Math.Clamp(val, 0f, 100f);
            }
        }

        if (gpuLoad == null || (d3dLoad != null && d3dLoad > gpuLoad))
            gpuLoad = d3dLoad ?? gpuLoad;

        gpuTemp ??= fallbackTemp;
    }

    private static void ReadMotherboardAndFanSensors(
        IHardware hw,
        ref float? mbCpuTemp,
        ref int maxFanRpm,
        ref float? maxFanControl)
    {
        foreach (ISensor sensor in hw.Sensors)
        {
            if (sensor.Value == null) continue;
            float val = sensor.Value.Value;

            if (sensor.SensorType == SensorType.Fan && val is > 0f and < 15000f)
            {
                int rpm = (int)Math.Round(val);
                if (rpm > maxFanRpm)
                    maxFanRpm = rpm;
            }
            else if (sensor.SensorType == SensorType.Control && val is >= 0f and <= 100f)
            {
                if (maxFanControl == null || val > maxFanControl.Value)
                    maxFanControl = val;
            }
            else if (sensor.SensorType == SensorType.Temperature && val is > 22f and < 115f)
            {
                if (sensor.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase) ||
                    sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))
                {
                    mbCpuTemp = val;
                }
            }
        }

        foreach (IHardware sub in hw.SubHardware)
        {
            ReadMotherboardAndFanSensors(sub, ref mbCpuTemp, ref maxFanRpm, ref maxFanControl);
        }
    }

    private float UpdateWin32CpuUsage()
    {
        if (!GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt))
            return _lastValidCpuUsage;

        ulong idle = ((ulong)idleFt.dwHighDateTime << 32) | idleFt.dwLowDateTime;
        ulong kernel = ((ulong)kernelFt.dwHighDateTime << 32) | kernelFt.dwLowDateTime;
        ulong user = ((ulong)userFt.dwHighDateTime << 32) | userFt.dwLowDateTime;

        ulong idleDiff = idle - _lastIdleTime;
        ulong kernelDiff = kernel - _lastKernelTime;
        ulong userDiff = user - _lastUserTime;

        _lastIdleTime = idle;
        _lastKernelTime = kernel;
        _lastUserTime = user;

        ulong totalSystem = kernelDiff + userDiff;
        if (totalSystem == 0) return _lastValidCpuUsage;

        float busy = (float)(totalSystem - idleDiff) * 100f / totalSystem;
        return Math.Clamp(busy, 0f, 100f);
    }

    private static string CleanHardwareName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Donanım";
        return raw
            .Replace("(R)", "")
            .Replace("(TM)", "")
            .Replace("13th Gen ", "")
            .Replace("12th Gen ", "")
            .Replace("14th Gen ", "")
            .Replace("Intel Core ", "")
            .Replace("GeForce ", "")
            .Replace("Laptop GPU", "")
            .Replace("Processor", "")
            .Replace("CPU", "")
            .Replace("NVIDIA ", "")
            .Replace("AMD ", "")
            .Trim();
    }

    public void Dispose()
    {
        try
        {
            if (_pdhQuery != IntPtr.Zero)
            {
                PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
            }
        }
        catch { }

        try { _hpBiosInstance?.Dispose(); } catch { }
        try { _hpDataInClass?.Dispose(); } catch { }
        try { _hpMsrDriverHandle?.Dispose(); } catch { }
        try { _pciMutex?.Dispose(); } catch { }
        try { _computer.Close(); } catch { }
    }

    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);

        public void VisitHardware(IHardware hardware)
        {
            hardware.Update();
            foreach (IHardware subHardware in hardware.SubHardware)
                subHardware.Accept(this);
        }

        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }

    #region Native Win32 Interop (Kernel32 + PDH)

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    private const uint PDH_FMT_DOUBLE = 0x00000200;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PDH_FMT_COUNTERVALUE
    {
        [FieldOffset(0)]
        public uint CStatus;

        [FieldOffset(8)]
        public double doubleValue;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        ref ulong lpInBuffer,
        uint nInBufferSize,
        out ulong lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr hCounter, uint dwFormat, out uint lpdwType, out PDH_FMT_COUNTERVALUE pValue);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);

    #endregion
}
