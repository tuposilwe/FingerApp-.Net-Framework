using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using MANTRA;

namespace FingerApp
{
    internal class Program
    {
        private static MFS100 mfs100;
        private static string datapath = "FingerData";
        private static int quality = 60;
        private static int timeout = 20000;
        private static bool isInitialized = false;
        private static bool isDeviceAttached = false;

        static void Main(string[] args)
        {
            // Create data directory
            if (!Directory.Exists(datapath))
            {
                Directory.CreateDirectory(datapath);
            }

            mfs100 = new MFS100(""); // Empty key as in the working code

            // Set up event handlers for device attachment/detachment
            mfs100.OnMFS100Attached += OnMFS100Attached;
            mfs100.OnMFS100Detached += OnMFS100Detached;
            mfs100.OnCaptureCompleted += OnCaptureCompleted;
            mfs100.OnPreview += OnPreview;

            Console.WriteLine("=== MFS100 Fingerprint Scanner ===");
            Console.WriteLine("Waiting for device...");
            Console.WriteLine();

            // Try initial detection
            CheckDeviceStatus();

            bool running = true;
            while (running)
            {
                Console.WriteLine("Commands:");
                Console.WriteLine("  'i' - Initialize device");
                if (isInitialized)
                {
                    Console.WriteLine("  'a' - Start capture");
                    Console.WriteLine("  's' - Stop capture");
                    Console.WriteLine("  'u' - Uninitialize");
                }
                Console.WriteLine("  'c' - Check device status");
                Console.WriteLine("  'q' - Quit");
                Console.Write("Enter command: ");

                var key = Console.ReadKey(true);
                Console.WriteLine();

                switch (key.KeyChar)
                {
                    case 'i':
                    case 'I':
                        InitializeDevice();
                        break;

                    case 'a':
                    case 'A':
                        if (isInitialized)
                            StartCapture();
                        else
                            Console.WriteLine("Device not initialized. Please initialize first.");
                        break;

                    case 's':
                    case 'S':
                        if (isInitialized)
                            StopCapture();
                        else
                            Console.WriteLine("Device not initialized. Please initialize first.");
                        break;

                    case 'u':
                    case 'U':
                        if (isInitialized)
                            Uninitialize();
                        else
                            Console.WriteLine("Device not initialized.");
                        break;

                    case 'c':
                    case 'C':
                        CheckDeviceStatus();
                        break;

                    case 'q':
                    case 'Q':
                        running = false;
                        break;

                    default:
                        Console.WriteLine("Invalid command.");
                        break;
                }

                Console.WriteLine();
            }

            // Cleanup
            if (isInitialized)
            {
                mfs100.Uninit();
                Console.WriteLine("Device uninitialized.");
            }
            Console.WriteLine("Application exited.");
        }

        // Event handler for device attachment
        private static void OnMFS100Attached()
        {
            isDeviceAttached = true;
            Console.WriteLine("🎯 Device plugged in!");

            // Auto-initialize when device is plugged in
            if (!isInitialized)
            {
                Console.WriteLine("Attempting to auto-initialize device...");
                InitializeDevice();
            }
        }

        // Event handler for device detachment
        private static void OnMFS100Detached()
        {
            isDeviceAttached = false;
            Console.WriteLine("⚠️ Device unplugged!");

            // Auto-uninitialize when device is unplugged
            if (isInitialized)
            {
                Console.WriteLine("Auto-uninitializing device...");
                isInitialized = false;
                // Note: We don't call Uninit() here because device is already gone
            }
        }

        static void CheckDeviceStatus()
        {
            try
            {
                // Try to get device info to check if device is present
                if (isDeviceAttached)
                {
                    Console.WriteLine("✅ Device is connected and ready.");
                }
                else
                {
                    Console.WriteLine("❌ No device detected. Please plug in the MFS100 scanner.");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error checking device status: {ex.Message}");
            }
        }

        static void InitializeDevice()
        {
            if (isInitialized)
            {
                Console.WriteLine("Device is already initialized.");
                return;
            }

            if (!isDeviceAttached)
            {
                Console.WriteLine("No device detected. Please plug in the MFS100 scanner first.");
                return;
            }

            try
            {
                Console.WriteLine("Initializing device...");
                int ret = mfs100.Init();
                if (ret != 0)
                {
                    Console.WriteLine("Init error: " + mfs100.GetErrorMsg(ret));
                    isInitialized = false;
                }
                else
                {
                    DeviceInfo deviceInfo = mfs100.GetDeviceInfo();
                    Console.WriteLine("✅ Device initialized successfully!");
                    Console.WriteLine("Device Info:");
                    Console.WriteLine("  Make: " + deviceInfo.Make);
                    Console.WriteLine("  Serial: " + deviceInfo.SerialNo);
                    Console.WriteLine("  Model: " + deviceInfo.Model);
                    isInitialized = true;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error during initialization: " + ex.Message);
                isInitialized = false;
            }
        }

        static void StartCapture()
        {
            if (!isInitialized)
            {
                Console.WriteLine("Device not initialized. Please initialize first.");
                return;
            }

            if (!isDeviceAttached)
            {
                Console.WriteLine("Device not connected. Please plug in the scanner.");
                return;
            }

            try
            {
                Console.WriteLine("Starting capture... Please place your finger on the scanner.");
                int ret = mfs100.StartCapture(quality, timeout, true);
                if (ret != 0)
                {
                    Console.WriteLine("Start capture error: " + mfs100.GetErrorMsg(ret));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error starting capture: " + ex.Message);
            }
        }

        static void StopCapture()
        {
            if (!isInitialized)
            {
                Console.WriteLine("Device not initialized. Please initialize first.");
                return;
            }

            if (!isDeviceAttached)
            {
                Console.WriteLine("Device not connected.");
                return;
            }

            try
            {
                Console.WriteLine("Stopping capture...");
                int ret = mfs100.StopCapture();
                if (ret == 0)
                {
                    Console.WriteLine("Capture stopped successfully.");
                }
                else
                {
                    Console.WriteLine("Stop capture error: " + mfs100.GetErrorMsg(ret));
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error stopping capture: " + ex.Message);
            }
        }

        static void Uninitialize()
        {
            if (!isInitialized)
            {
                Console.WriteLine("Device not initialized.");
                return;
            }

            try
            {
                Console.WriteLine("Uninitializing device...");
                int ret = mfs100.Uninit();
                if (ret == 0)
                {
                    Console.WriteLine("Device uninitialized successfully.");
                    isInitialized = false;
                }
                else
                {
                    Console.WriteLine("Uninit error: " + mfs100.GetErrorMsg(ret));
                    isInitialized = false;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Error during uninit: " + ex.Message);
                isInitialized = false;
            }
        }

        // Event handler for capture completion
        private static void OnCaptureCompleted(bool status, int errorCode, string errorMsg, FingerData fingerprintData)
        {
            if (status)
            {
                Console.WriteLine("✅ Fingerprint captured successfully!");
                Console.WriteLine($"  Quality: {fingerprintData.Quality}, Nfiq: {fingerprintData.Nfiq}");

                try
                {
                    string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

                    // Save all fingerprint data
                    File.WriteAllBytes(Path.Combine(datapath, $"ISOTemplate_{timestamp}.iso"), fingerprintData.ISOTemplate);
                    File.WriteAllBytes(Path.Combine(datapath, $"ISOImage_{timestamp}.iso"), fingerprintData.ISOImage);
                    File.WriteAllBytes(Path.Combine(datapath, $"AnsiTemplate_{timestamp}.ansi"), fingerprintData.ANSITemplate);
                    File.WriteAllBytes(Path.Combine(datapath, $"RawData_{timestamp}.raw"), fingerprintData.RawData);
                    File.WriteAllBytes(Path.Combine(datapath, $"WSQImage_{timestamp}.wsq"), fingerprintData.WSQImage);

                    // Save BMP image
                    fingerprintData.FingerImage.Save(Path.Combine(datapath, $"FingerImage_{timestamp}.bmp"), ImageFormat.Bmp);

                    Console.WriteLine($"✅ Fingerprint data saved to: {Path.GetFullPath(datapath)}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Error saving fingerprint data: " + ex.Message);
                }
            }
            else
            {
                Console.WriteLine($"❌ Capture failed: {errorCode} - {errorMsg}");
            }

            Console.WriteLine("Ready for next command...");
        }

        // Event handler for preview (live feedback)
        private static void OnPreview(FingerData fingerprintData)
        {
            if (fingerprintData != null)
            {
                Console.WriteLine($"👁️ Preview - Quality: {fingerprintData.Quality}");
            }
        }
    }
}