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

        // Matching database
        private static Dictionary<string, byte[]> fingerprintDatabase = new Dictionary<string, byte[]>();
        private static string databasePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Fingerprints",
            "Database"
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

            if (!Directory.Exists(databasePath))
                Directory.CreateDirectory(databasePath);

            mfs100.OnPreview += OnPreview;
            mfs100.OnCaptureCompleted += OnCaptureCompleted;

            // Load existing fingerprint database
            LoadFingerprintDatabase();

            Console.WriteLine("MFS100 IPC SERVER STARTED...");
            Console.WriteLine("Listening on Named Pipe: MFS100Pipe");
            Console.WriteLine($"Loaded {fingerprintDatabase.Count} fingerprints from database");

            Task.Run(() => ServerLoop());

            Console.WriteLine("Press ENTER to exit.");
            Console.ReadLine();
        }

        static async Task ServerLoop()
        {
            while (true)
            {
                NamedPipeServerStream server = null;
                try
                {
                    using (server = new NamedPipeServerStream(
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
                catch (TimeoutException)
                {
                    Console.WriteLine("Connection timeout.");
                }
                catch (IOException ex)
                {
                    Console.WriteLine($"IO Error: {ex.Message}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Pipe error: {ex.Message}");
                }
                finally
                {
                    server?.Dispose();
                }
            }
        }

        static string HandleCommand(string cmd)
        {
            try
            {
                var parts = cmd.Split('|');
                string command = parts[0];

                switch (command)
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

                    // New Matching Commands
                    case "ENROLL":
                        if (parts.Length < 2)
                            return "ERROR: Missing user ID";

                        if (lastFingerData == null)
                            return "ERROR: No fingerprint captured";

                        if (lastFingerData.Quality < requiredQuality ||
                            lastFingerData.Nfiq > requiredNFIQ)
                            return $"ERROR: Quality too low (Q:{lastFingerData.Quality}, NFIQ:{lastFingerData.Nfiq})";

                        return EnrollFingerprint(parts[1], lastFingerData);

                    case "VERIFY":
                        if (parts.Length < 2)
                            return "ERROR: Missing user ID";

                        if (lastFingerData == null)
                            return "ERROR: No fingerprint captured";

                        return VerifyFingerprint(parts[1], lastFingerData);

                    case "IDENTIFY":
                        if (lastFingerData == null)
                            return "ERROR: No fingerprint captured";

                        return IdentifyFingerprint(lastFingerData);

                    case "LIST_USERS":
                        return ListEnrolledUsers();

                    case "DELETE_USER":
                        if (parts.Length < 2)
                            return "ERROR: Missing user ID";

                        return DeleteUser(parts[1]);

                    case "GET_DATABASE_INFO":
                        return $"Total Users: {fingerprintDatabase.Count}";

                    case "MATCH_TEMPLATES":
                        if (parts.Length < 3)
                            return "ERROR: Need two templates to match";

                        return MatchTemplates(parts[1], parts[2]);

                    case "GET_LAST_TEMPLATE":
                        if (lastFingerData == null)
                            return "ERROR: No template available";

                        return Convert.ToBase64String(lastFingerData.ISOTemplate);

                    default:
                        return "ERROR: Unknown command";
                }
            }
            catch (Exception ex)
            {
                return "ERROR:" + ex.Message;
            }
        }

        #region Fingerprint Matching Functions
        static string EnrollFingerprint(string userId, FingerData fingerData)
        {
            try
            {
                if (fingerprintDatabase.ContainsKey(userId))
                    return "ERROR: User already enrolled";

                // Save fingerprint template to database
                fingerprintDatabase[userId] = fingerData.ISOTemplate;

                // Save to file for persistence
                string templatePath = Path.Combine(databasePath, $"{userId}.iso");
                File.WriteAllBytes(templatePath, fingerData.ISOTemplate);

                // Also save ANSI template
                string ansiPath = Path.Combine(databasePath, $"{userId}_ansi.iso");
                File.WriteAllBytes(ansiPath, fingerData.ANSITemplate);

                // Save user info
                string infoPath = Path.Combine(databasePath, $"{userId}.info");
                File.WriteAllText(infoPath,
                    $"UserID: {userId}\n" +
                    $"Enrollment Date: {DateTime.Now}\n" +
                    $"Quality: {fingerData.Quality}\n" +
                    $"NFIQ: {fingerData.Nfiq}\n" +
                    $"Template Size: {fingerData.ISOTemplate.Length} bytes");

                Console.WriteLine($"Enrolled user: {userId}");
                return $"OK: User {userId} enrolled successfully";
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        static string VerifyFingerprint(string userId, FingerData fingerData)
        {
            try
            {
                if (!fingerprintDatabase.ContainsKey(userId))
                    return "ERROR: User not found";

                byte[] storedTemplate = fingerprintDatabase[userId];
                byte[] currentTemplate = fingerData.ISOTemplate;

                int score = 0;

                // Correct call to MatchISO(probe, gallery, ref score)
                int result = mfs100.MatchISO(currentTemplate, storedTemplate, ref score);

                if (result != 0)
                    return $"ERROR: Matching failed. Code: {result}";

                // Recommended threshold from MANTRA/MFS100 ISO matching
                int threshold = 140;

                if (score >= threshold)
                    return $"MATCH: Score {score} - User verified";
                else
                    return $"NO_MATCH: Score {score} - Verification failed";
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }


     
        static string IdentifyFingerprint(FingerData fingerData)
        {
            try
            {
                if (fingerprintDatabase.Count == 0)
                    return "ERROR: Database is empty";

                byte[] currentTemplate = fingerData.ISOTemplate;

                string bestMatchUser = "NO_MATCH";
                int bestScore = 0;

                // Recommended threshold from MFS100 ISO Matching
                int threshold = 140;

                foreach (var entry in fingerprintDatabase)
                {
                    byte[] storedTemplate = entry.Value;
                    int score = 0;

                    // Compare probe (current) with gallery (stored)
                    int result = mfs100.MatchISO(currentTemplate, storedTemplate, ref score);

                    if (result != 0)
                    {
                        // Skip failed match attempts but don’t break the loop
                        continue;
                    }

                    // Identify best scoring match above threshold
                    if (score > bestScore && score >= threshold)
                    {
                        bestScore = score;
                        bestMatchUser = entry.Key;
                    }
                }

                if (bestScore >= threshold)
                    return $"IDENTIFIED: {bestMatchUser} (Score: {bestScore})";
                else
                    return "NO_MATCH: No matching fingerprint found";
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }


        static string ListEnrolledUsers()
        {
            if (fingerprintDatabase.Count == 0)
                return "No users enrolled";

            StringBuilder sb = new StringBuilder();
            sb.AppendLine("Enrolled Users:");
            int i = 1;
            foreach (var userId in fingerprintDatabase.Keys.OrderBy(k => k))
            {
                string infoPath = Path.Combine(databasePath, $"{userId}.info");
                if (File.Exists(infoPath))
                {
                    var info = File.ReadAllText(infoPath);
                    sb.AppendLine($"{i}. {userId} - {info.Split('\n')[0]}");
                }
                else
                {
                    sb.AppendLine($"{i}. {userId}");
                }
                i++;
            }
            return sb.ToString();
        }

        static string DeleteUser(string userId)
        {
            try
            {
                if (!fingerprintDatabase.ContainsKey(userId))
                    return "ERROR: User not found";

                fingerprintDatabase.Remove(userId);

                // Delete associated files
                string[] filesToDelete = {
                    Path.Combine(databasePath, $"{userId}.iso"),
                    Path.Combine(databasePath, $"{userId}_ansi.iso"),
                    Path.Combine(databasePath, $"{userId}.info")
                };

                foreach (string file in filesToDelete)
                {
                    if (File.Exists(file))
                        File.Delete(file);
                }

                return $"OK: User {userId} deleted";
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

static string MatchTemplates(string template1Base64, string template2Base64)
{
    try
    {
        byte[] template1 = Convert.FromBase64String(template1Base64);
        byte[] template2 = Convert.FromBase64String(template2Base64);

        int score = 0;

        // probe = template1, gallery = template2
        int result = mfs100.MatchISO(template1, template2, ref score);

        if (result != 0)
        {
            return $"ERROR: Matching failed. Code: {result}";
        }

        int threshold = 140; // MFS100 recommended ISO threshold
        bool isMatch = score >= threshold;

        return $"Match Score: {score} - {(isMatch ? "MATCH" : "NO MATCH")}";
    }
    catch (Exception ex)
    {
        return $"ERROR: {ex.Message}";
    }
}

        static void LoadFingerprintDatabase()
        {
            try
            {
                if (!Directory.Exists(databasePath))
                    return;

                var isoFiles = Directory.GetFiles(databasePath, "*.iso")
                    .Where(f => !f.EndsWith("_ansi.iso"));

                foreach (var file in isoFiles)
                {
                    string userId = Path.GetFileNameWithoutExtension(file);
                    byte[] template = File.ReadAllBytes(file);

                    if (!fingerprintDatabase.ContainsKey(userId))
                    {
                        fingerprintDatabase[userId] = template;
                        Console.WriteLine($"Loaded fingerprint for: {userId}");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error loading database: {ex.Message}");
            }
        }
        #endregion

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

                var info = mfs100.GetDeviceInfo();
                if (info != null)
                {
                    return $"CONNECTED|Model:{info.Model}|Serial:{info.SerialNo}";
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