using System;
using System.Collections.Generic;
using System.IO;
using System.Management;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using ProfileShift.Models;

namespace ProfileShift.Core
{
    public static class PrinterMigrator
    {
        public static List<PrinterInfo> ExtractPrintersDeduplicated(Action<string>? log = null)
        {
            var printers = new List<PrinterInfo>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Name, DriverName, PortName, Shared FROM Win32_Printer");
                using var results = searcher.Get();

                foreach (ManagementBaseObject obj in results)
                {
                    using (obj)
                    {
                        string name = obj["Name"]?.ToString() ?? string.Empty;
                        string driverName = obj["DriverName"]?.ToString() ?? string.Empty;
                        string portName = obj["PortName"]?.ToString() ?? string.Empty;
                        bool isShared = Convert.ToBoolean(obj["Shared"] ?? false);

                        if (string.IsNullOrWhiteSpace(name)) continue;

                        if (name.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("OneNote", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("PDF", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("XPS", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Fax", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (!seenNames.Add(name))
                            continue;

                        var (hostAddress, portNumber) = LookupTcpIpPortDetails(portName);
                        bool isNetworkQueue = name.StartsWith(@"\\", StringComparison.Ordinal);

                        printers.Add(new PrinterInfo
                        {
                            Name = name,
                            DriverName = driverName,
                            PortName = portName,
                            PortHostAddress = hostAddress,
                            PortNumber = portNumber,
                            IsNetworkPrinter = isNetworkQueue,
                            Shared = isShared
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning] Printer extraction error: {ex.Message}");
            }

            return printers;
        }

        private static (string HostAddress, int PortNumber) LookupTcpIpPortDetails(string portName)
        {
            if (string.IsNullOrWhiteSpace(portName))
                return (string.Empty, 9100);

            try
            {
                string keyPath = $@"SYSTEM\CurrentControlSet\Control\Print\Monitors\Standard TCP/IP Port\Ports\{portName}";
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(keyPath);
                if (key != null)
                {
                    string host = key.GetValue("HostName")?.ToString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(host))
                        host = key.GetValue("IPAddress")?.ToString() ?? string.Empty;

                    int port = key.GetValue("PortNumber") is int p && p > 0 ? p : 9100;
                    return (host, port);
                }
            }
            catch { }

            // Fallback: check if port name itself looks like an IPv4 address (e.g. IP_192.168.1.50 or 192.168.1.50)
            var match = Regex.Match(portName, @"\b(\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3})\b");
            if (match.Success)
                return (match.Groups[1].Value, 9100);

            return (string.Empty, 9100);
        }

        public static void RestorePrinters(List<PrinterInfo> printers, Action<string>? log = null)
        {
            if (printers == null || printers.Count == 0)
                return;

            foreach (var printer in printers)
            {
                try
                {
                    if (printer.IsNetworkPrinter || printer.Name.StartsWith(@"\\", StringComparison.Ordinal))
                    {
                        var res = ProcessRunner.Run(
                            "rundll32.exe",
                            new[] { "printui.dll,PrintUIEntry", "/in", "/n", printer.Name, "/q" },
                            TimeSpan.FromSeconds(25));

                        if (res.ExitCode == 0)
                            log?.Invoke($"  Connected network printer: {printer.Name}");
                        else
                            log?.Invoke($"[Warning]   Could not connect network printer '{printer.Name}' (code {res.ExitCode}).");
                    }
                    else if (!string.IsNullOrWhiteSpace(printer.PortHostAddress))
                    {
                        RestoreTcpIpPrinter(printer, log);
                    }
                    else
                    {
                        log?.Invoke($"[Warning]   Local/USB printer '{printer.Name}' (Driver: {printer.DriverName}) requires manual driver/hardware installation.");
                    }
                }
                catch (Exception ex)
                {
                    log?.Invoke($"[Warning]   Printer '{printer.Name}' restore error: {ex.Message}");
                }
            }
        }

        private static void RestoreTcpIpPrinter(PrinterInfo printer, Action<string>? log)
        {
            string portName = string.IsNullOrWhiteSpace(printer.PortName)
                ? $"IP_{printer.PortHostAddress}"
                : printer.PortName;
            int portNumber = printer.PortNumber > 0 ? printer.PortNumber : 9100;

            try
            {
                var scope = new ManagementScope(@"\\.\root\cimv2", new ConnectionOptions { EnablePrivileges = true });
                scope.Connect();

                // 1. Ensure Standard TCP/IP Printer Port exists
                if (!WmiInstanceExists(scope, "Win32_TCPIPPrinterPort", "Name", portName))
                {
                    using var portClass = new ManagementClass(scope, new ManagementPath("Win32_TCPIPPrinterPort"), null);
                    using ManagementObject portInstance = portClass.CreateInstance();
                    portInstance["Name"] = portName;
                    portInstance["Protocol"] = 1u; // Raw
                    portInstance["HostAddress"] = printer.PortHostAddress;
                    portInstance["PortNumber"] = (uint)portNumber;
                    portInstance["SNMPEnabled"] = false;
                    portInstance.Put(new PutOptions { Type = PutType.UpdateOrCreate });
                }

                // 2. Skip if printer already exists
                if (WmiInstanceExists(scope, "Win32_Printer", "Name", printer.Name))
                {
                    log?.Invoke($"  TCP/IP printer already exists: {printer.Name}");
                    return;
                }

                // 3. Verify printer driver is installed on target OS
                if (string.IsNullOrWhiteSpace(printer.DriverName) || !IsPrinterDriverInstalled(scope, printer.DriverName))
                {
                    log?.Invoke($"[Warning]   TCP/IP port '{printer.PortHostAddress}' created for '{printer.Name}', but driver '{printer.DriverName}' is not installed on this PC.");
                    return;
                }

                // 4. Create printer queue via managed WMI
                using var printerClass = new ManagementClass(scope, new ManagementPath("Win32_Printer"), null);
                using ManagementObject printerInstance = printerClass.CreateInstance();
                printerInstance["Name"] = printer.Name;
                printerInstance["DeviceID"] = printer.Name;
                printerInstance["DriverName"] = printer.DriverName;
                printerInstance["PortName"] = portName;
                printerInstance["Network"] = false;
                printerInstance["Shared"] = false;
                printerInstance.Put(new PutOptions { Type = PutType.CreateOnly });

                log?.Invoke($"  Restored TCP/IP printer: {printer.Name} ({printer.PortHostAddress})");
            }
            catch (Exception ex)
            {
                log?.Invoke($"[Warning]   Failed to restore TCP/IP printer '{printer.Name}': {ex.Message}");
            }
        }

        private static bool WmiInstanceExists(ManagementScope scope, string wmiClass, string propertyName, string value)
        {
            string escaped = value.Replace("\\", "\\\\").Replace("'", "\\'");
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT {propertyName} FROM {wmiClass} WHERE {propertyName} = '{escaped}'"));
            using var results = searcher.Get();
            foreach (ManagementBaseObject obj in results)
            {
                using (obj)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsPrinterDriverInstalled(ManagementScope scope, string driverName)
        {
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery("SELECT Name FROM Win32_PrinterDriver"));
            using var results = searcher.Get();
            foreach (ManagementBaseObject obj in results)
            {
                using (obj)
                {
                    string wmiDriver = obj["Name"]?.ToString() ?? string.Empty;
                    if (string.Equals(wmiDriver, driverName, StringComparison.OrdinalIgnoreCase) ||
                        wmiDriver.StartsWith(driverName + ",", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            return false;
        }
    }
}
