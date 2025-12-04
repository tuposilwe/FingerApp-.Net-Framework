using MANTRA;
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Tasks;

namespace FingerApp
{
    class Program
    {
        private static MFS100 mfs100 = new MFS100("");
        private static bool isInitialized = false;
        private static bool deviceConnected = false;
        private static bool wasInitializedBeforeDisconnect = false;
        private static FingerData lastFingerData;
        private static string savePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Fingerprints"
        );

        // SQLite database
        private static string databasePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "Fingerprints",
            "fingerprints.db"
        );

        private static SQLiteConnection dbConnection;

        // Quality threshold settings
        private static int requiredQuality = 60;
        private static int requiredNFIQ = 2;
        private static bool captureEnabled = false;
        private static List<FingerData> qualityDataBuffer = new List<FingerData>();

        static void Main(string[] args)
        {
            if (!Directory.Exists(savePath))
                Directory.CreateDirectory(savePath);

            // Initialize SQLite database
            InitializeDatabase();

            // Initialize MFS100 event handlers
            InitializeMFSEventHandlers();

            // Check initial device status
            CheckInitialDeviceStatus();

            Console.WriteLine("MFS100 IPC SERVER STARTED...");
            Console.WriteLine("Listening on Named Pipe: MFS100Pipe");
            Console.WriteLine($"Database location: {databasePath}");

            // Start server loop
            Task.Run(() => ServerLoop());

            Console.WriteLine("Press ENTER to exit.");
            Console.ReadLine();

            // Cleanup
            Cleanup();
        }

        static void InitializeMFSEventHandlers()
        {
            mfs100.OnMFS100Attached += OnDeviceAttached;
            mfs100.OnMFS100Detached += OnDeviceDetached;
            mfs100.OnPreview += OnPreview;
            mfs100.OnCaptureCompleted += OnCaptureCompleted;
        }

        static void OnDeviceAttached()
        {
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] MFS100 Device Attached");
            deviceConnected = true;

            // Try to auto-initialize if previously initialized
            if (wasInitializedBeforeDisconnect)
            {
                Console.WriteLine("Auto-initializing device...");
                int ret = mfs100.Init();
                if (ret == 0)
                {
                    isInitialized = true;
                    Console.WriteLine("Device auto-initialized successfully");
                }
                else
                {
                    Console.WriteLine($"Auto-initialization failed: {mfs100.GetErrorMsg(ret)}");
                }
            }
        }

        static void OnDeviceDetached()
        {
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] MFS100 Device Detached");
            deviceConnected = false;

            // Remember if device was initialized before disconnect
            wasInitializedBeforeDisconnect = isInitialized;

            // Reset initialization state
            isInitialized = false;
            captureEnabled = false;
            qualityDataBuffer.Clear();
            lastFingerData = null;

            // Stop any ongoing capture
            try
            {
                mfs100.StopCapture();
            }
            catch { }

            Console.WriteLine("Device disconnected. Waiting for reconnection...");
        }

        static void CheckInitialDeviceStatus()
        {
            try
            {
                if (mfs100.IsConnected())
                {
                    Console.WriteLine($"Device initially connected ");
                    deviceConnected = true;
                }
                else
                {
                    Console.WriteLine("No device initially connected");
                    deviceConnected = false;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Device status check failed: {ex.Message}");
                deviceConnected = false;
            }
        }

        static void Cleanup()
        {
            try
            {
                // Stop capture if running
                if (captureEnabled)
                {
                    mfs100.StopCapture();
                }

                // Uninitialize if initialized
                if (isInitialized)
                {
                    mfs100.Uninit();
                }

                // Close database connection
                dbConnection?.Close();

                Console.WriteLine("Cleanup completed");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error during cleanup: {ex.Message}");
            }
        }

        static void InitializeDatabase()
        {
            try
            {
                string connectionString = $"Data Source={databasePath};Version=3;";
                dbConnection = new SQLiteConnection(connectionString);
                dbConnection.Open();

                // Create tables if they don't exist
                using (var cmd = new SQLiteCommand(dbConnection))
                {
                    // Main fingerprint table
                    cmd.CommandText = @"
                        CREATE TABLE IF NOT EXISTS fingerprints (
                            user_id TEXT PRIMARY KEY,
                            iso_template BLOB NOT NULL,
                            ansi_template BLOB,
                            wsq_image BLOB,
                            quality INTEGER,
                            nfiq INTEGER,
                            enrollment_date DATETIME DEFAULT CURRENT_TIMESTAMP,
                            last_used DATETIME,
                            use_count INTEGER DEFAULT 0
                        )";
                    cmd.ExecuteNonQuery();

                    // User info table
                    cmd.CommandText = @"
                        CREATE TABLE IF NOT EXISTS user_info (
                            user_id TEXT PRIMARY KEY,
                            full_name TEXT,
                            department TEXT,
                            notes TEXT,
                            FOREIGN KEY (user_id) REFERENCES fingerprints(user_id)
                        )";
                    cmd.ExecuteNonQuery();

                    // Matching history table
                    cmd.CommandText = @"
                        CREATE TABLE IF NOT EXISTS matching_history (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            user_id TEXT,
                            match_date DATETIME DEFAULT CURRENT_TIMESTAMP,
                            match_score INTEGER,
                            match_result TEXT,
                            probe_quality INTEGER,
                            FOREIGN KEY (user_id) REFERENCES fingerprints(user_id)
                        )";
                    cmd.ExecuteNonQuery();

                    Console.WriteLine("Database initialized successfully.");
                }

                // Get count of enrolled users
                using (var cmd = new SQLiteCommand("SELECT COUNT(*) FROM fingerprints", dbConnection))
                {
                    var count = cmd.ExecuteScalar();
                    Console.WriteLine($"Loaded {count} fingerprints from database");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error initializing database: {ex.Message}");
            }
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
                            await writer.WriteAsync(response);
                            writer.Flush();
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
                if (string.IsNullOrEmpty(cmd))
                    return "ERROR: Empty command";

                var parts = cmd.Split('|');
                string command = parts[0];

                switch (command)
                {
                    case "INIT":
                        if (!deviceConnected)
                            return "ERROR: Device not connected";

                        int ret = mfs100.Init();
                        if (ret == 0)
                        {
                            isInitialized = true;
                            wasInitializedBeforeDisconnect = true;
                            return "OK";
                        }
                        return "ERROR:" + mfs100.GetErrorMsg(ret);

                    case "UNINIT":
                        mfs100.Uninit();
                        isInitialized = false;
                        wasInitializedBeforeDisconnect = false;
                        captureEnabled = false;
                        qualityDataBuffer.Clear();
                        return "OK";

                    case "START":
                        if (!deviceConnected)
                            return "ERROR: Device not connected";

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
                        if (!deviceConnected)
                            return "ERROR: Device not connected";

                        if (lastFingerData == null || lastFingerData.FingerImage == null)
                            return "ERROR: No preview";

                        // Return preview with quality info
                        return ConvertPreviewWithQualityInfo(lastFingerData);

                    case "GET_CAPTURE":
                        if (!deviceConnected)
                            return "ERROR: Device not connected";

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

                    case "GET_DEVICE_CONNECTION_STATUS":
                        if (deviceConnected)
                        {
                            if (isInitialized)
                                return "CONNECTED_AND_INITIALIZED";
                            else
                                return "CONNECTED_NOT_INITIALIZED";
                        }
                        else
                        {
                            return "DISCONNECTED";
                        }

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

                    // SQLite-based Matching Commands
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
                        return GetDatabaseInfo();

                    case "MATCH_TEMPLATES":
                        if (parts.Length < 3)
                            return "ERROR: Need two templates to match";

                        return MatchTemplates(parts[1], parts[2]);

                    case "GET_LAST_TEMPLATE":
                        if (lastFingerData == null)
                            return "ERROR: No template available";

                        return Convert.ToBase64String(lastFingerData.ISOTemplate);

                    // Enhanced SQLite Commands
                    case "ENROLL_WITH_INFO":
                        if (parts.Length < 4)
                            return "ERROR: Missing parameters (user_id|full_name|department)";

                        if (lastFingerData == null)
                            return "ERROR: No fingerprint captured";

                        return EnrollFingerprintWithInfo(parts[1], parts[2], parts[3], lastFingerData);

                    case "GET_USER_INFO":
                        if (parts.Length < 2)
                            return "ERROR: Missing user ID";

                        return GetUserInfo(parts[1]);

                    case "UPDATE_USER_INFO":
                        if (parts.Length < 4)
                            return "ERROR: Missing parameters (user_id|full_name|department)";

                        return UpdateUserInfo(parts[1], parts[2], parts[3]);

                    case "SEARCH_USERS":
                        if (parts.Length < 2)
                            return "ERROR: Missing search term";

                        return SearchUsers(parts[1]);

                    case "GET_MATCHING_HISTORY":
                        if (parts.Length < 2)
                            return "ERROR: Missing user ID";

                        return GetMatchingHistory(parts[1]);

                    case "EXPORT_DATABASE":
                        return ExportDatabase();

                    case "IMPORT_DATABASE":
                        if (parts.Length < 2)
                            return "ERROR: Missing import file path";

                        return ImportDatabase(parts[1]);

                    default:
                        return "ERROR: Unknown command";
                }
            }
            catch (Exception ex)
            {
                return "ERROR:" + ex.Message;
            }
        }

        #region SQLite Fingerprint Management Functions
        static string EnrollFingerprint(string userId, FingerData fingerData)
        {
            try
            {
                using (var cmd = new SQLiteCommand(dbConnection))
                {
                    // Check if user already exists
                    cmd.CommandText = "SELECT COUNT(*) FROM fingerprints WHERE user_id = @user_id";
                    cmd.Parameters.AddWithValue("@user_id", userId);
                    var count = Convert.ToInt32(cmd.ExecuteScalar());

                    if (count > 0)
                        return "ERROR: User already enrolled";

                    // Insert fingerprint data
                    cmd.CommandText = @"
                        INSERT INTO fingerprints 
                        (user_id, iso_template, ansi_template, wsq_image, quality, nfiq, enrollment_date) 
                        VALUES (@user_id, @iso, @ansi, @wsq, @quality, @nfiq, @date)";

                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("@user_id", userId);
                    cmd.Parameters.AddWithValue("@iso", fingerData.ISOTemplate);
                    cmd.Parameters.AddWithValue("@ansi", fingerData.ANSITemplate);
                    cmd.Parameters.AddWithValue("@wsq", fingerData.WSQImage);
                    cmd.Parameters.AddWithValue("@quality", fingerData.Quality);
                    cmd.Parameters.AddWithValue("@nfiq", fingerData.Nfiq);
                    cmd.Parameters.AddWithValue("@date", DateTime.Now);

                    int rowsAffected = cmd.ExecuteNonQuery();

                    if (rowsAffected > 0)
                    {
                        Console.WriteLine($"Enrolled user: {userId}");
                        return $"OK: User {userId} enrolled successfully";
                    }
                    else
                    {
                        return "ERROR: Failed to enroll user";
                    }
                }
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        static string EnrollFingerprintWithInfo(string userId, string fullName, string department, FingerData fingerData)
        {
            try
            {
                // Begin transaction
                using (var transaction = dbConnection.BeginTransaction())
                {
                    try
                    {
                        // Check if user already exists
                        using (var cmd = new SQLiteCommand(dbConnection))
                        {
                            cmd.CommandText = "SELECT COUNT(*) FROM fingerprints WHERE user_id = @user_id";
                            cmd.Parameters.AddWithValue("@user_id", userId);
                            var count = Convert.ToInt32(cmd.ExecuteScalar());

                            if (count > 0)
                                return "ERROR: User already enrolled";
                        }

                        // Insert fingerprint data
                        using (var cmd = new SQLiteCommand(dbConnection))
                        {
                            cmd.CommandText = @"
                                INSERT INTO fingerprints 
                                (user_id, iso_template, ansi_template, quality, nfiq) 
                                VALUES (@user_id, @iso, @ansi, @quality, @nfiq)";

                            cmd.Parameters.AddWithValue("@user_id", userId);
                            cmd.Parameters.AddWithValue("@iso", fingerData.ISOTemplate);
                            cmd.Parameters.AddWithValue("@ansi", fingerData.ANSITemplate);
                            cmd.Parameters.AddWithValue("@quality", fingerData.Quality);
                            cmd.Parameters.AddWithValue("@nfiq", fingerData.Nfiq);

                            cmd.ExecuteNonQuery();
                        }

                        // Insert user info
                        using (var cmd = new SQLiteCommand(dbConnection))
                        {
                            cmd.CommandText = @"
                                INSERT INTO user_info 
                                (user_id, full_name, department) 
                                VALUES (@user_id, @full_name, @department)";

                            cmd.Parameters.AddWithValue("@user_id", userId);
                            cmd.Parameters.AddWithValue("@full_name", fullName);
                            cmd.Parameters.AddWithValue("@department", department);

                            cmd.ExecuteNonQuery();
                        }

                        transaction.Commit();
                        return $"OK: User {userId} enrolled with additional info";
                    }
                    catch
                    {
                        transaction.Rollback();
                        throw;
                    }
                }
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
                // Get stored template from database
                byte[] storedTemplate = null;
                using (var cmd = new SQLiteCommand(dbConnection))
                {
                    cmd.CommandText = "SELECT iso_template FROM fingerprints WHERE user_id = @user_id";
                    cmd.Parameters.AddWithValue("@user_id", userId);

                    using (var reader = cmd.ExecuteReader())
                    {
                        if (!reader.Read())
                            return "ERROR: User not found";

                        storedTemplate = (byte[])reader["iso_template"];
                    }
                }

                byte[] currentTemplate = fingerData.ISOTemplate;
                int score = 0;

                // Correct call to MatchISO(probe, gallery, ref score)
                int result = mfs100.MatchISO(currentTemplate, storedTemplate, ref score);

                if (result != 0)
                    return $"ERROR: Matching failed. Code: {result}";

                // Update usage statistics
                UpdateUserUsage(userId, score);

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
                // Get all stored templates
                var templates = new Dictionary<string, byte[]>();
                using (var cmd = new SQLiteCommand(dbConnection))
                {
                    cmd.CommandText = "SELECT user_id, iso_template FROM fingerprints";
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            string userId = reader["user_id"].ToString();
                            byte[] template = (byte[])reader["iso_template"];
                            templates[userId] = template;
                        }
                    }
                }

                if (templates.Count == 0)
                    return "ERROR: Database is empty";

                byte[] currentTemplate = fingerData.ISOTemplate;
                string bestMatchUser = "NO_MATCH";
                int bestScore = 0;

                // Recommended threshold from MFS100 ISO Matching
                int threshold = 140;

                foreach (var entry in templates)
                {
                    byte[] storedTemplate = entry.Value;
                    int score = 0;

                    // Compare probe (current) with gallery (stored)
                    int result = mfs100.MatchISO(currentTemplate, storedTemplate, ref score);

                    if (result != 0)
                    {
                        // Skip failed match attempts but don't break the loop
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
                {
                    // Update usage statistics for matched user
                    UpdateUserUsage(bestMatchUser, bestScore);
                    return $"IDENTIFIED: {bestMatchUser} (Score: {bestScore})";
                }
                else
                {
                    return "NO_MATCH: No matching fingerprint found";
                }
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        static void UpdateUserUsage(string userId, int matchScore)
        {
            try
            {
                using (var cmd = new SQLiteCommand(dbConnection))
                {
                    // Update fingerprint usage stats
                    cmd.CommandText = @"
                        UPDATE fingerprints 
                        SET last_used = @last_used, 
                            use_count = COALESCE(use_count, 0) + 1 
                        WHERE user_id = @user_id";

                    cmd.Parameters.AddWithValue("@user_id", userId);
                    cmd.Parameters.AddWithValue("@last_used", DateTime.Now);
                    cmd.ExecuteNonQuery();

                    // Add to matching history
                    cmd.CommandText = @"
                        INSERT INTO matching_history 
                        (user_id, match_score, match_result, probe_quality) 
                        VALUES (@user_id, @score, @result, @quality)";

                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("@user_id", userId);
                    cmd.Parameters.AddWithValue("@score", matchScore);
                    cmd.Parameters.AddWithValue("@result", matchScore >= 140 ? "MATCH" : "NO_MATCH");
                    cmd.Parameters.AddWithValue("@quality", lastFingerData?.Quality);
                    cmd.ExecuteNonQuery();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error updating user usage: {ex.Message}");
            }
        }

        static string ListEnrolledUsers()
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("Enrolled Users:");

                using (var cmd = new SQLiteCommand(dbConnection))
                {
                    cmd.CommandText = @"
                        SELECT f.user_id, f.enrollment_date, f.use_count, 
                               COALESCE(ui.full_name, '') as full_name
                        FROM fingerprints f
                        LEFT JOIN user_info ui ON f.user_id = ui.user_id
                        ORDER BY f.user_id";

                    using (var reader = cmd.ExecuteReader())
                    {
                        int i = 1;
                        while (reader.Read())
                        {
                            string userId = reader["user_id"].ToString();
                            string fullName = reader["full_name"].ToString();
                            DateTime enrollmentDate = Convert.ToDateTime(reader["enrollment_date"]);
                            int useCount = Convert.ToInt32(reader["use_count"]);

                            if (!string.IsNullOrEmpty(fullName))
                                sb.AppendLine($"{i}. {userId} - {fullName} (Used: {useCount} times, Enrolled: {enrollmentDate:yyyy-MM-dd})");
                            else
                                sb.AppendLine($"{i}. {userId} (Used: {useCount} times, Enrolled: {enrollmentDate:yyyy-MM-dd})");
                            i++;
                        }
                    }
                }

                if (sb.ToString().Contains("1."))
                {
                    Console.WriteLine(sb.ToString());
                    return sb.ToString();
                }
                else
                    return "No users enrolled";
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        static string DeleteUser(string userId)
        {
            try
            {
                using (var transaction = dbConnection.BeginTransaction())
                {
                    try
                    {
                        int rowsAffected = 0;

                        // Delete from all related tables
                        using (var cmd = new SQLiteCommand(dbConnection))
                        {
                            // Delete from matching_history first (foreign key constraint)
                            cmd.CommandText = "DELETE FROM matching_history WHERE user_id = @user_id";
                            cmd.Parameters.AddWithValue("@user_id", userId);
                            cmd.ExecuteNonQuery();

                            // Delete from user_info
                            cmd.CommandText = "DELETE FROM user_info WHERE user_id = @user_id";
                            cmd.ExecuteNonQuery();

                            // Delete from fingerprints
                            cmd.CommandText = "DELETE FROM fingerprints WHERE user_id = @user_id";
                            rowsAffected = cmd.ExecuteNonQuery();
                        }

                        transaction.Commit();

                        if (rowsAffected > 0)
                            return $"OK: User {userId} deleted";
                        else
                            return "ERROR: User not found";
                    }
                    catch
                    {
                        transaction.Rollback();
                        throw;
                    }
                }
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        static string GetDatabaseInfo()
        {
            try
            {
                StringBuilder sb = new StringBuilder();

                using (var cmd = new SQLiteCommand(dbConnection))
                {
                    // Get total users
                    cmd.CommandText = "SELECT COUNT(*) FROM fingerprints";
                    int totalUsers = Convert.ToInt32(cmd.ExecuteScalar());

                    // Get total matches
                    cmd.CommandText = "SELECT COUNT(*) FROM matching_history";
                    int totalMatches = Convert.ToInt32(cmd.ExecuteScalar());

                    // Get most recent enrollment
                    cmd.CommandText = "SELECT MAX(enrollment_date) FROM fingerprints";
                    var lastEnrollment = cmd.ExecuteScalar();
                    string lastEnrollmentStr = lastEnrollment != DBNull.Value ?
                        Convert.ToDateTime(lastEnrollment).ToString("yyyy-MM-dd HH:mm") : "Never";

                    // Get most used user
                    cmd.CommandText = @"
                        SELECT user_id, use_count 
                        FROM fingerprints 
                        ORDER BY use_count DESC 
                        LIMIT 1";

                    string mostUsedUser = "None";
                    int mostUsedCount = 0;
                    using (var reader = cmd.ExecuteReader())
                    {
                        if (reader.Read())
                        {
                            mostUsedUser = reader["user_id"].ToString();
                            mostUsedCount = Convert.ToInt32(reader["use_count"]);
                        }
                    }

                    sb.AppendLine("=== Database Information ===");
                    sb.AppendLine($"Total Users: {totalUsers}");
                    sb.AppendLine($"Total Matches Recorded: {totalMatches}");
                    sb.AppendLine($"Last Enrollment: {lastEnrollmentStr}");
                    sb.AppendLine($"Most Used User: {mostUsedUser} ({mostUsedCount} times)");
                    sb.AppendLine($"Database Size: {GetDatabaseSize()} MB");
                    sb.AppendLine($"Database Location: {databasePath}");
                }

                return sb.ToString();
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        static double GetDatabaseSize()
        {
            if (File.Exists(databasePath))
            {
                FileInfo fi = new FileInfo(databasePath);
                return Math.Round(fi.Length / (1024.0 * 1024.0), 2);
            }
            return 0;
        }

        static string GetUserInfo(string userId)
        {
            try
            {
                using (var cmd = new SQLiteCommand(dbConnection))
                {
                    cmd.CommandText = @"
                        SELECT f.user_id, f.enrollment_date, f.last_used, f.use_count, 
                               f.quality, f.nfiq, ui.full_name, ui.department, ui.notes
                        FROM fingerprints f
                        LEFT JOIN user_info ui ON f.user_id = ui.user_id
                        WHERE f.user_id = @user_id";

                    cmd.Parameters.AddWithValue("@user_id", userId);

                    using (var reader = cmd.ExecuteReader())
                    {
                        if (!reader.Read())
                            return "ERROR: User not found";

                        StringBuilder sb = new StringBuilder();
                        sb.AppendLine($"=== User Information: {userId} ===");
                        sb.AppendLine($"Full Name: {reader["full_name"]}");
                        sb.AppendLine($"Department: {reader["department"]}");
                        sb.AppendLine($"Enrollment Date: {Convert.ToDateTime(reader["enrollment_date"]):yyyy-MM-dd HH:mm}");
                        sb.AppendLine($"Last Used: {(reader["last_used"] != DBNull.Value ? Convert.ToDateTime(reader["last_used"]).ToString("yyyy-MM-dd HH:mm") : "Never")}");
                        sb.AppendLine($"Use Count: {reader["use_count"]}");
                        sb.AppendLine($"Enrollment Quality: {reader["quality"]}");
                        sb.AppendLine($"Enrollment NFIQ: {reader["nfiq"]}");
                        sb.AppendLine($"Notes: {reader["notes"]}");

                        return sb.ToString();
                    }
                }
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        static string UpdateUserInfo(string userId, string fullName, string department)
        {
            try
            {
                using (var cmd = new SQLiteCommand(dbConnection))
                {
                    // Check if user exists
                    cmd.CommandText = "SELECT COUNT(*) FROM fingerprints WHERE user_id = @user_id";
                    cmd.Parameters.AddWithValue("@user_id", userId);
                    var count = Convert.ToInt32(cmd.ExecuteScalar());

                    if (count == 0)
                        return "ERROR: User not found";

                    // Insert or update user info
                    cmd.CommandText = @"
                        INSERT OR REPLACE INTO user_info 
                        (user_id, full_name, department) 
                        VALUES (@user_id, @full_name, @department)";

                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("@user_id", userId);
                    cmd.Parameters.AddWithValue("@full_name", fullName);
                    cmd.Parameters.AddWithValue("@department", department);

                    int rowsAffected = cmd.ExecuteNonQuery();

                    if (rowsAffected > 0)
                        return $"OK: User info updated for {userId}";
                    else
                        return "ERROR: Failed to update user info";
                }
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        static string SearchUsers(string searchTerm)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine($"Search Results for '{searchTerm}':");

                using (var cmd = new SQLiteCommand(dbConnection))
                {
                    cmd.CommandText = @"
                        SELECT f.user_id, ui.full_name, ui.department, f.enrollment_date
                        FROM fingerprints f
                        LEFT JOIN user_info ui ON f.user_id = ui.user_id
                        WHERE f.user_id LIKE @search OR 
                              ui.full_name LIKE @search OR 
                              ui.department LIKE @search
                        ORDER BY f.user_id";

                    cmd.Parameters.AddWithValue("@search", $"%{searchTerm}%");

                    using (var reader = cmd.ExecuteReader())
                    {
                        int i = 1;
                        while (reader.Read())
                        {
                            string userId = reader["user_id"].ToString();
                            string fullName = reader["full_name"].ToString();
                            string department = reader["department"].ToString();
                            DateTime enrollmentDate = Convert.ToDateTime(reader["enrollment_date"]);

                            if (!string.IsNullOrEmpty(fullName))
                                sb.AppendLine($"{i}. {userId} - {fullName} ({department}) - Enrolled: {enrollmentDate:yyyy-MM-dd}");
                            else
                                sb.AppendLine($"{i}. {userId} - Enrolled: {enrollmentDate:yyyy-MM-dd}");
                            i++;
                        }
                    }
                }

                if (sb.ToString().Contains("1."))
                    return sb.ToString();
                else
                    return "No users found matching search criteria";
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        static string GetMatchingHistory(string userId)
        {
            try
            {
                using (var cmd = new SQLiteCommand(dbConnection))
                {
                    cmd.CommandText = @"
                        SELECT mh.match_date, mh.match_score, mh.match_result, mh.probe_quality
                        FROM matching_history mh
                        WHERE mh.user_id = @user_id
                        ORDER BY mh.match_date DESC
                        LIMIT 50";

                    cmd.Parameters.AddWithValue("@user_id", userId);

                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine($"=== Matching History for {userId} ===");

                    int i = 1;
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            DateTime matchDate = Convert.ToDateTime(reader["match_date"]);
                            int matchScore = Convert.ToInt32(reader["match_score"]);
                            string matchResult = reader["match_result"].ToString();
                            int probeQuality = reader["probe_quality"] != DBNull.Value ?
                                Convert.ToInt32(reader["probe_quality"]) : 0;

                            sb.AppendLine($"{i}. {matchDate:yyyy-MM-dd HH:mm} - Score: {matchScore} - Result: {matchResult} - Probe Quality: {probeQuality}");
                            i++;
                        }
                    }

                    if (i == 1)
                        return "No matching history found for this user";

                    return sb.ToString();
                }
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        static string ExportDatabase()
        {
            try
            {
                string exportPath = Path.Combine(
                    Path.GetDirectoryName(databasePath),
                    $"fingerprint_export_{DateTime.Now:yyyyMMdd_HHmmss}.sqlite");

                File.Copy(databasePath, exportPath, true);
                return $"OK: Database exported to {exportPath}";
            }
            catch (Exception ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        static string ImportDatabase(string importPath)
        {
            try
            {
                if (!File.Exists(importPath))
                    return "ERROR: Import file not found";

                // Backup current database
                string backupPath = Path.Combine(
                    Path.GetDirectoryName(databasePath),
                    $"fingerprint_backup_{DateTime.Now:yyyyMMdd_HHmmss}.sqlite");

                File.Copy(databasePath, backupPath, true);

                // Replace with imported database
                File.Copy(importPath, databasePath, true);

                // Reinitialize connection
                dbConnection?.Close();
                InitializeDatabase();

                return $"OK: Database imported successfully. Backup saved to {backupPath}";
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
            else
            {
                Console.WriteLine($"Capture failed: {msg} (Error: {err})");
            }
        }

        static string ConvertPreviewWithQualityInfo(FingerData data)
        {
            try
            {
                using (var ms = new MemoryStream())
                {
                    data.FingerImage.Save(ms, ImageFormat.Bmp);
                    string base64Image = Convert.ToBase64String(ms.ToArray());

                    // Return image + quality info
                    return $"{base64Image}|{data.Quality}|{data.Nfiq}";
                }
            }
            catch (Exception ex)
            {
                return $"ERROR: Failed to convert preview - {ex.Message}";
            }
        }

        static string SaveCapturedFiles(FingerData data)
        {
            try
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
            catch (Exception ex)
            {
                return $"ERROR: Failed to save files - {ex.Message}";
            }
        }

        static string GetDeviceStatus()
        {
            try
            {
                if (!deviceConnected)
                {
                    return "DEVICE_DISCONNECTED|No MFS100 device found";
                }

                if (!isInitialized)
                {
                    try
                    {
                        var deviceInfo = mfs100.GetDeviceInfo();
                        if (deviceInfo != null && !string.IsNullOrEmpty(deviceInfo.SerialNo))
                        {
                            return $"DEVICE_CONNECTED|NOT_INITIALIZED|Model:{deviceInfo.Model}|Serial:{deviceInfo.SerialNo}";
                        }
                    }
                    catch
                    {
                        return "DEVICE_CONNECTED|ERROR_GETTING_INFO";
                    }
                    return "DEVICE_CONNECTED|NOT_INITIALIZED";
                }

                var info = mfs100.GetDeviceInfo();
                if (info != null)
                {
                    return $"DEVICE_CONNECTED|INITIALIZED|Model:{info.Model}|Serial:{info.SerialNo}";
                }
                else
                {
                    return "DEVICE_CONNECTED|ERROR_GETTING_INFO";
                }
            }
            catch (Exception ex)
            {
                return $"ERROR:{ex.Message}";
            }
        }
    }
}