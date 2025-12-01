using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Tasks;
using MANTRA;
using System.Drawing;
using System.Drawing.Imaging;
using System.Collections.Generic;
using System.Linq;

namespace FingerApp
{
    class Program
    {
        private static MFS100 mfs100 = new MFS100("");
        private static bool isInitialized = false;
        private static FingerData lastFingerData;
        private static string savePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Fingerprints"
        );

        // Quality threshold settings
        private static int requiredQuality = 60;
        private static int requiredNFIQ = 2;
        private static bool captureEnabled = false;
        private static List<FingerData> qualityDataBuffer = new List<FingerData>();

        static void Main(string[] args)
        {
            if (!Directory.Exists(savePath))
                Directory.CreateDirectory(savePath);

            mfs100.OnPreview += OnPreview;
            mfs100.OnCaptureCompleted += OnCaptureCompleted;

            Console.WriteLine("MFS100 IPC SERVER STARTED...");
            Console.WriteLine("Listening on Named Pipe: MFS100Pipe");

            Console.WriteLine();

            Task.Run(() => ServerLoop());

            Console.WriteLine("Press ENTER to exit.");
            Console.ReadLine();
        }

        static async Task ServerLoop()
        {
            while (true)
            {
                using (var server = new NamedPipeServerStream(
                    "MFS100Pipe",
                    PipeDirection.InOut,
                    1,
                    PipeTransmissionMode.Message))
                {
                    await server.WaitForConnectionAsync();
                    Console.WriteLine("Client connected.");


                    using (var reader = new StreamReader(server))
                    using (var writer = new StreamWriter(server) { AutoFlush = true })
                    {
                        string command = await reader.ReadLineAsync();
                        string response = HandleCommand(command);
                        await writer.WriteLineAsync(response);
                    }
                }
            }
        }

        static string HandleCommand(string cmd)
        {
            try
            {
                switch (cmd)
                {
                    case "INIT":
                        int ret = mfs100.Init();
                        if (ret == 0)
                        {
                            isInitialized = true;
                            return "OK";
                        }
                        return "ERROR:" + mfs100.GetErrorMsg(ret);

                    case "UNINIT":
                        mfs100.Uninit();
                        isInitialized = false;
                        captureEnabled = false;
                        qualityDataBuffer.Clear();
                        return "OK";

                    case "START":
                        if (!isInitialized)
                            return "ERROR: Not initialized";

                        ret = mfs100.StartCapture(60, 15000, true);
                        captureEnabled = true;
                        return ret == 0 ? "OK" : "ERROR:" + mfs100.GetErrorMsg(ret);

                    case "STOP":
                        ret = mfs100.StopCapture();
                        captureEnabled = false;
                        qualityDataBuffer.Clear();
                        return ret == 0 ? "OK" : "ERROR:" + mfs100.GetErrorMsg(ret);

                    case "GET_PREVIEW":
                        if (lastFingerData == null || lastFingerData.FingerImage == null)
                            return "ERROR: No preview";

                        // Return preview with quality info
                        return ConvertPreviewWithQualityInfo(lastFingerData);

                    case "GET_CAPTURE":
                        if (lastFingerData == null)
                            return "ERROR: No capture";

                        // Check quality before saving
                        if (lastFingerData.Quality >= requiredQuality &&
                            lastFingerData.Nfiq >= 0 && lastFingerData.Nfiq <= requiredNFIQ)
                        {
                            return SaveCapturedFiles(lastFingerData);
                        }
                        else
                        {
                            return $"ERROR: Quality check failed (Quality: {lastFingerData.Quality}, NFIQ: {lastFingerData.Nfiq})";
                        }

                    case "GET_STATUS":
                        return GetDeviceStatus();

                    case "GET_QUALITY_THRESHOLD":
                        return $"{requiredQuality}|{requiredNFIQ}";

                    case "SET_QUALITY_THRESHOLD":
                        // Expecting format: "SET_QUALITY_THRESHOLD|71|2"
                        var parts = cmd.Split('|');
                        if (parts.Length == 3)
                        {
                            if (int.TryParse(parts[1], out int quality) &&
                                int.TryParse(parts[2], out int nfiq))
                            {
                                requiredQuality = quality;
                                requiredNFIQ = nfiq;
                                return "OK";
                            }
                        }
                        return "ERROR: Invalid format";

                    case "CAPTURE_WHEN_READY":
                        // This command will wait for a good quality capture
                        captureEnabled = true;
                        qualityDataBuffer.Clear();
                        return "WAITING_FOR_QUALITY";

                    case "GET_BEST_CAPTURE":
                        if (qualityDataBuffer.Any())
                        {
                            var bestCapture = qualityDataBuffer
                                .OrderByDescending(d => d.Quality)
                                .ThenBy(d => d.Nfiq)
                                .FirstOrDefault();

                            if (bestCapture != null &&
                                bestCapture.Quality >= requiredQuality &&
                                bestCapture.Nfiq >= 0 && bestCapture.Nfiq <= requiredNFIQ)
                            {
                                return SaveCapturedFiles(bestCapture);
                            }
                        }
                        return "ERROR: No quality capture available";

                    default:
                        return "ERROR: Unknown command";
                }
            }
            catch (Exception ex)
            {
                return "ERROR:" + ex.Message;
            }
        }

        static void OnPreview(FingerData data)
        {
            lastFingerData = data;

            // Store quality data if capture is enabled
            if (captureEnabled && data != null)
            {
                qualityDataBuffer.Add(data);

                // Keep only recent data (last 10 samples)
                if (qualityDataBuffer.Count > 10)
                    qualityDataBuffer.RemoveAt(0);

                // Auto-capture if quality is good
                if (data.Quality >= requiredQuality &&
                    data.Nfiq >= 0 && data.Nfiq <= requiredNFIQ)
                {
                    // You could trigger auto-save here if needed
                    Console.WriteLine($"Good quality detected! Quality: {data.Quality}, NFIQ: {data.Nfiq}");
                }
            }
        }

        static void OnCaptureCompleted(bool status, int err, string msg, FingerData data)
        {
            if (status)
            {
                lastFingerData = data;
                Console.WriteLine($"Capture completed. Quality: {data.Quality}, NFIQ: {data.Nfiq}");
            }
        }

        static string ConvertPreviewWithQualityInfo(FingerData data)
        {
            using (var ms = new MemoryStream())
            {
                data.FingerImage.Save(ms, ImageFormat.Bmp);
                string base64Image = Convert.ToBase64String(ms.ToArray());

                // Return image + quality info
                return $"{base64Image}|{data.Quality}|{data.Nfiq}";
            }
        }

        static string SaveCapturedFiles(FingerData data)
        {
            string ts = DateTime.Now.ToString("yyyyMMdd_HHmmss");

            string isoPath = Path.Combine(savePath, "ISO_" + ts + ".iso");
            string ansiPath = Path.Combine(savePath, "ANSI_" + ts + ".ansi");
            string wsqPath = Path.Combine(savePath, "WSQ_" + ts + ".wsq");
            string imgPath = Path.Combine(savePath, "IMG_" + ts + ".bmp");
            string qualityInfoPath = Path.Combine(savePath, "QUALITY_" + ts + ".txt");

            File.WriteAllBytes(isoPath, data.ISOTemplate);
            File.WriteAllBytes(ansiPath, data.ANSITemplate);
            File.WriteAllBytes(wsqPath, data.WSQImage);

            using (var bmp = data.FingerImage)
            {
                bmp.Save(imgPath, ImageFormat.Bmp);
            }

            // Save quality info
            File.WriteAllText(qualityInfoPath,
                $"Quality: {data.Quality}\nNFIQ: {data.Nfiq}\nDateTime: {DateTime.Now}\n");

            return $"{isoPath}|{ansiPath}|{wsqPath}|{imgPath}|Quality:{data.Quality}|NFIQ:{data.Nfiq}";
        }

        static string GetDeviceStatus()
        {
            try
            {
                if (!isInitialized)
                {
                    // Try to get basic device info even if not initialized
                    try
                    {
                        var deviceInfo = mfs100.GetDeviceInfo();
                        if (deviceInfo != null && !string.IsNullOrEmpty(deviceInfo.SerialNo))
                        {
                            return $"NOT_INITIALIZED|Serial:{deviceInfo.SerialNo}|Model:{deviceInfo.Model}";
                        }
                    }
                    catch
                    {
                        // If we can't get device info, it's probably not connected
                    }
                    return "NOT_INITIALIZED";
                }

                // Get detailed device info when initialized
                var info = mfs100.GetDeviceInfo();
                if (info != null)
                {
                    return $"CONNECTED|" + $"Model:{info.Model}|";
                          
                }
                else
                {
                    return "ERROR: Unable to get device information";
                }
            }
            catch (Exception ex)
            {
                return $"ERROR:{ex.Message}";
            }
        }
    }
}