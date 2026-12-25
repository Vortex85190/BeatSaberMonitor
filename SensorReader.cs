using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using LibreHardwareMonitor.Hardware;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HardwareHud
{
    /// <summary>Dernière mesure. NaN = capteur indisponible.</summary>
    internal sealed class SensorSnapshot
    {
        public float CpuTemp = float.NaN;
        public float CpuLoad = float.NaN;
        public float GpuTemp = float.NaN;
        public float GpuLoad = float.NaN;
        public float VramUsedGb = float.NaN;
        public float VramTotalGb = float.NaN;
        public float VramTemp = float.NaN;
        public float GpuHotSpot = float.NaN;
        public float RamUsedGb = float.NaN;
        public float RamTotalGb = float.NaN;
    }

    /// <summary>
    /// Lit les capteurs dans un thread séparé (hardware.Update() est lent) via LibreHardwareMonitorLib.
    /// Note : la température CPU nécessite en général les droits administrateur (pilote du lib).
    /// </summary>
    internal sealed class SensorReader : IDisposable
    {
        volatile int _intervalMs;

        /// <summary>Intervalle de lecture (ms), modifiable à chaud depuis le menu.</summary>
        public int IntervalMs
        {
            get { return _intervalMs; }
            set { _intervalMs = Math.Max(250, Math.Min(10000, value)); }
        }
        readonly IPA.Logging.Logger _log;
        Computer _pc;
        Thread _thread;
        volatile bool _run;
        volatile int _pollCount;
        bool _warned;
        bool _logged;
        volatile SensorSnapshot _latest = new SensorSnapshot();

        public SensorSnapshot Latest => _latest;
        public bool HasPolledEnough => _pollCount >= 3;

        PerformanceCounter _cpuLoadCounter;
        bool _isAdministrator;

        public SensorReader(int intervalMs, IPA.Logging.Logger log)
        {
            _intervalMs = intervalMs;
            _log = log;
        }

        public void Start()
        {
            try
            {
                _isAdministrator = new System.Security.Principal.WindowsPrincipal(
                    System.Security.Principal.WindowsIdentity.GetCurrent())
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);

                _cpuLoadCounter = new PerformanceCounter(
                    "Processor",
                    "% Processor Time",
                    "_Total",
                    true);

                _cpuLoadCounter.NextValue();
                Thread.Sleep(500);

                _pc = new Computer
                {
                    IsCpuEnabled = _isAdministrator,
                    IsGpuEnabled = true,
                    IsMemoryEnabled = true
                };

                _pc.Open();
            }
            catch (Exception e)
            {
                _log.Error("Initialisation des capteurs impossible : " + e);
                _pc = null;
                return;
            }

            _run = true;
            _thread = new Thread(Loop) { IsBackground = true, Name = "HardwareHud-Sensors" };
            _thread.Start();
        }

        void Loop()
        {
            while (_run)
            {
                try
                {
                    _latest = Poll();
                    _pollCount++;
                }
                catch (Exception e)
                {
                    if (!_warned) { _warned = true; _log.Warn("Erreur de lecture capteurs : " + e.Message); }
                }
                Thread.Sleep(_intervalMs);
            }
        }

        SensorSnapshot Poll()
        {
            foreach (var hw in _pc.Hardware) UpdateRec(hw);

            var s = new SensorSnapshot();

            var cpu = _pc.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Cpu);
            // Sélectionne la meilleure carte graphique active (NVIDIA / AMD dédiée en priorité, sinon Intel Arc / iGPU)
            var gpu = SelectBestGpu(_pc.Hardware);

            if (!_logged)
            {
                _logged = true;
                LogSensors(cpu, gpu);
            }

            if (cpu != null)
            {
                s.CpuTemp = CpuTemperature(cpu);
            }

            s.CpuLoad = ReadCpuLoad();

            if (gpu != null)
            {
                s.GpuTemp = FirstOfTemp(gpu, "GPU Core", "GPU Package", "GPU Hot Spot", "GPU HotSpot");
                s.GpuLoad = FirstOfNonNegative(gpu, SensorType.Load, "GPU Core", "D3D 3D", "GPU Utilization");
                (s.VramUsedGb, s.VramTotalGb) = ReadVramGb(gpu);
                s.VramTemp = VramTemperature(gpu);
                s.GpuHotSpot = FirstOfNamed(gpu, "GPU Hot Spot", "GPU HotSpot");
            }

            var mem = _pc.Hardware.FirstOrDefault(h => h.HardwareType == HardwareType.Memory);
            if (mem != null)
            {
                float used = Find(mem, SensorType.Data, "Memory Used");
                float avail = Find(mem, SensorType.Data, "Memory Available");
                if (!float.IsNaN(used))
                {
                    s.RamUsedGb = used;
                    if (!float.IsNaN(avail)) s.RamTotalGb = used + avail;
                }
            }

            return s;
        }

        // Diagnostic écrit une seule fois dans le log BSIPA (Logs\...) : droits admin + capteurs de temp CPU vus
        void LogSensors(IHardware cpu, IHardware gpu)
        {
            try
            {
                bool admin = new System.Security.Principal.WindowsPrincipal(
                    System.Security.Principal.WindowsIdentity.GetCurrent())
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
                _log.Info("HardwareHud diag - admin: " + admin);
                foreach (var hw in new[] { cpu, gpu })
                {
                    if (hw == null) continue;
                    _log.Info("HardwareHud diag - " + hw.HardwareType + ": " + hw.Name);
                    foreach (var x in AllSensors(hw).Where(x =>
                        x.SensorType == SensorType.Temperature ||
                        x.SensorType == SensorType.Load ||
                        x.SensorType == SensorType.SmallData ||
                        x.SensorType == SensorType.Data))
                        _log.Info($"HardwareHud diag -   [{x.SensorType}] '{x.Name}' = {(x.Value.HasValue ? x.Value.Value.ToString("0.0") : "null")}");
                }
            }
            catch (Exception e)
            {
                _log.Warn("HardwareHud diag impossible : " + e.Message);
            }
        }

        static void UpdateRec(IHardware hw)
        {
            hw.Update();
            foreach (var sub in hw.SubHardware) UpdateRec(sub);
        }

        static IHardware SelectBestGpu(IEnumerable<IHardware> hardware)
        {
            var gpus = hardware.Where(h =>
                h.HardwareType == HardwareType.GpuNvidia ||
                h.HardwareType == HardwareType.GpuAmd ||
                h.HardwareType == HardwareType.GpuIntel).ToList();

            if (gpus.Count == 0) return null;

            return gpus
                .OrderByDescending(g => g.HardwareType != HardwareType.GpuIntel ? 1 : 0)
                .ThenByDescending(g => AllSensors(g).Count(s => s.Value.HasValue))
                .FirstOrDefault();
        }

        public string GetAvailabilitySummary(string lang)
        {
            if (_pollCount == 0)
            {
                return lang switch
                {
                    "fr" => "Détection des capteurs en cours...",
                    "ja" => "センサーを検出中...",
                    "ko" => "센서 감지 중...",
                    _ => "Detecting sensors..."
                };
            }

            var s = _latest;
            var missing = new List<string>();
            if (float.IsNaN(s.CpuTemp))
                missing.Add(lang == "fr" ? "Temp. CPU" : lang == "ja" ? "CPU温度" : lang == "ko" ? "CPU 온도" : "CPU Temp");
            if (float.IsNaN(s.CpuLoad))
                missing.Add(lang == "fr" ? "Charge CPU" : lang == "ja" ? "CPU使用率" : lang == "ko" ? "CPU 사용률" : "CPU Load");
            if (float.IsNaN(s.GpuTemp))
                missing.Add(lang == "fr" ? "Temp. GPU" : lang == "ja" ? "GPU温度" : lang == "ko" ? "GPU 온도" : "GPU Temp");
            if (float.IsNaN(s.GpuLoad))
                missing.Add(lang == "fr" ? "Charge GPU" : lang == "ja" ? "GPU使用率" : lang == "ko" ? "GPU 사용률" : "GPU Load");
            if (float.IsNaN(s.VramUsedGb))
                missing.Add("VRAM");
            if (float.IsNaN(s.VramTemp))
                missing.Add(lang == "fr" ? "Temp. VRAM" : lang == "ja" ? "VRAM温度" : lang == "ko" ? "VRAM 온도" : "VRAM Temp");
            if (float.IsNaN(s.RamUsedGb))
                missing.Add("RAM");
            if (float.IsNaN(s.GpuHotSpot))
                missing.Add("GPU Hot Spot");

            if (missing.Count == 0)
            {
                return lang switch
                {
                    "fr" => "Capteurs : tous disponibles sur ce PC.",
                    "ja" => "センサー: すべて利用可能です。",
                    "ko" => "센서: 모두 사용 가능합니다.",
                    _ => "Sensors: all available on this PC."
                };
            }

            string list = string.Join(", ", missing);
            return lang switch
            {
                "fr" => "Indisponible sur ce PC : " + list,
                "ja" => "このPCで利用不可: " + list,
                "ko" => "이 PC에서 사용 불가: " + list,
                _ => "Unavailable on this PC: " + list
            };
        }

        static IEnumerable<ISensor> AllSensors(IHardware hw)
        {
            return hw.Sensors.Concat(hw.SubHardware.SelectMany(AllSensors));
        }

        static float Find(IHardware hw, SensorType type, string name)
        {
            var sensor = AllSensors(hw).FirstOrDefault(x => x.SensorType == type && x.Name == name);
            return sensor?.Value ?? float.NaN;
        }

        static float FirstOfTemp(IHardware hw, params string[] names)
        {
            foreach (var n in names)
            {
                var v = Find(hw, SensorType.Temperature, n);
                if (!float.IsNaN(v) && v > 0.5f) return v;
            }
            var any = AllSensors(hw).FirstOrDefault(x => x.SensorType == SensorType.Temperature && x.Value.HasValue && x.Value.Value > 0.5f);
            return any?.Value ?? float.NaN;
        }

        static float FirstOfNonNegative(IHardware hw, SensorType type, params string[] names)
        {
            foreach (var n in names)
            {
                var v = Find(hw, type, n);
                if (!float.IsNaN(v) && v >= 0f) return v;
            }
            var any = AllSensors(hw).FirstOrDefault(x => x.SensorType == type && x.Value.HasValue && x.Value.Value >= 0f);
            return any?.Value ?? float.NaN;
        }

        static (float usedGb, float totalGb) ReadVramGb(IHardware gpu)
        {
            // SmallData = MB (standard on NVIDIA & AMD), Data = GB (fallback on some drivers)
            float usedMb = Find(gpu, SensorType.SmallData, "GPU Memory Used");
            if (float.IsNaN(usedMb)) usedMb = Find(gpu, SensorType.SmallData, "D3D Dedicated Memory Used");

            float totalMb = Find(gpu, SensorType.SmallData, "GPU Memory Total");
            if (float.IsNaN(totalMb) && !float.IsNaN(usedMb))
            {
                float freeMb = Find(gpu, SensorType.SmallData, "GPU Memory Free");
                if (!float.IsNaN(freeMb)) totalMb = usedMb + freeMb;
            }

            float usedGb = !float.IsNaN(usedMb) ? usedMb / 1024f : Find(gpu, SensorType.Data, "GPU Memory Used");
            float totalGb = !float.IsNaN(totalMb) ? totalMb / 1024f : Find(gpu, SensorType.Data, "GPU Memory Total");

            if (float.IsNaN(usedGb))
            {
                float sharedMb = Find(gpu, SensorType.SmallData, "D3D Shared Memory Used");
                if (!float.IsNaN(sharedMb)) usedGb = sharedMb / 1024f;
            }
            return (usedGb, totalGb);
        }

        static float VramTemperature(IHardware gpu)
        {
            var v = FirstOfNamed(gpu, "GPU Memory Junction", "GPU Memory", "GPU VRAM");
            if (!float.IsNaN(v)) return v;

            var m = AllSensors(gpu).FirstOrDefault(x =>
                x.SensorType == SensorType.Temperature && x.Value.HasValue && x.Value.Value > 0.5f &&
                (x.Name.IndexOf("Memory", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 x.Name.IndexOf("VRAM", StringComparison.OrdinalIgnoreCase) >= 0));
            return m?.Value ?? float.NaN;
        }

        static float CpuTemperature(IHardware cpu)
        {
            // Intel : "CPU Package" ; AMD : "Core (Tctl/Tdie)" ou "Core (Tdie)"
            var v = FirstOfNamed(cpu, "CPU Package", "Core (Tctl/Tdie)", "Core (Tdie)", "Core Max");
            if (!float.IsNaN(v) && v > 0.5f) return v;

            // Sinon : moyenne des "Core #n"
            var cores = AllSensors(cpu)
                .Where(x => x.SensorType == SensorType.Temperature && x.Name.StartsWith("Core #") && x.Value.HasValue && x.Value.Value > 0.5f)
                .Select(x => x.Value.Value).ToList();
            if (cores.Count > 0) return cores.Average();

            var any = AllSensors(cpu).FirstOrDefault(x => x.SensorType == SensorType.Temperature && x.Value.HasValue && x.Value.Value > 0.5f);
            return any?.Value ?? float.NaN;
        }

        static float FirstOfNamed(IHardware hw, params string[] names)
        {
            foreach (var n in names)
            {
                var v = Find(hw, SensorType.Temperature, n);
                if (!float.IsNaN(v) && v > 0.5f) return v;
            }
            return float.NaN;
        }

        [DllImport("kernel32.dll")]
        static extern bool GetSystemTimes(
            out System.Runtime.InteropServices.ComTypes.FILETIME idleTime,
            out System.Runtime.InteropServices.ComTypes.FILETIME kernelTime,
            out System.Runtime.InteropServices.ComTypes.FILETIME userTime);

        long _lastIdle;
        long _lastKernel;
        long _lastUser;
        bool _hasCpuTimes;

        static long FileTimeToLong(
            System.Runtime.InteropServices.ComTypes.FILETIME value)
        {
            return ((long)value.dwHighDateTime << 32)
                | (uint)value.dwLowDateTime;
        }

        float ReadCpuLoad()
        {
            System.Runtime.InteropServices.ComTypes.FILETIME idle;
            System.Runtime.InteropServices.ComTypes.FILETIME kernel;
            System.Runtime.InteropServices.ComTypes.FILETIME user;

            if (!GetSystemTimes(out idle, out kernel, out user))
                return float.NaN;

            long idleValue = FileTimeToLong(idle);
            long kernelValue = FileTimeToLong(kernel);
            long userValue = FileTimeToLong(user);

            if (!_hasCpuTimes)
            {
                _lastIdle = idleValue;
                _lastKernel = kernelValue;
                _lastUser = userValue;
                _hasCpuTimes = true;
                return float.NaN;
            }

            long idleDelta = idleValue - _lastIdle;
            long totalDelta = (kernelValue - _lastKernel)
                + (userValue - _lastUser);

            _lastIdle = idleValue;
            _lastKernel = kernelValue;
            _lastUser = userValue;

            if (totalDelta <= 0)
                return float.NaN;

            return Math.Max(0f, Math.Min(100f,
                (1f - idleDelta / (float)totalDelta) * 100f));
        }

        public void Dispose()
        {
            _run = false;
            try { _thread?.Join(1500); } catch { }
            try { _pc?.Close(); } catch { }
            try { _cpuLoadCounter?.Dispose(); } catch { }
            _cpuLoadCounter = null;
        }
    }
}
