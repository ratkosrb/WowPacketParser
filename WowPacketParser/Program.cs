using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using WowPacketParser.Loading;
using WowPacketParser.Misc;
using WowPacketParser.Parsing.Parsers;
using WowPacketParser.SQL;
using System.Collections.Generic;
using Wintellect.PowerCollections;

namespace WowPacketParser
{
    public static class Program
    {
        public static string currentSniffFile = "";
        public static int currentSniffId => sniffFileNames.IndexOf(currentSniffFile);
        public static List<string> sniffFileNames = new List<string>();
        public static List<int> sniffFileBuilds = new List<int>();
        public static HashSet<Pair<string, int>> opcodeConnIdxSet = new HashSet<Pair<string, int>>();

        private static void Main(string[] args)
        {
            SetUpWindowTitle();
            SetUpConsole();

            var files = args.ToList();
            if (files.Count == 0)
            {
                PrintUsage();
                return;
            }

            // config options are handled in Misc.Settings
            Utilities.RemoveConfigOptions(ref files);

            if (!Utilities.GetFiles(ref files))
            {
                EndPrompt();
                return;
            }

            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;

            if (Settings.UseDBC)
            {
                var startTime = DateTime.Now;

                DBC.DBC.Load();

                var span = DateTime.Now.Subtract(startTime);
                Trace.WriteLine($"DBC loaded in { span.ToFormattedString() }.");
            }

            // Disable DB when we don't need its data (dumping to a binary file)
            if (!Settings.DumpFormatWithSQL())
            {
                SQLConnector.Enabled = false;
                SSHTunnel.Enabled = false;
            }
            else
                Filters.Initialize();

            SQLConnector.ReadDB();

            // make sure files are parsed in chronological order
            files = files.OrderBy(x => 
            {
                DateTime creation = File.GetCreationTime(x);
                DateTime modification = File.GetLastWriteTime(x);

                if (creation > modification)
                    return modification.Ticks;
                else
                    return creation.Ticks;
            }).ToList();

            var processStartTime = DateTime.Now;
            var count = 0;
            foreach (var file in files)
            {
                SessionHandler.ZStreams.Clear();
                if (Settings.ClientBuild != Enums.ClientVersionBuild.Zero)
                    ClientVersion.SetVersion(Settings.ClientBuild);

                ClientLocale.SetLocale(Settings.ClientLocale.ToString());

                // needs to be before processing
                currentSniffFile = Path.GetFileName(file);
                sniffFileNames.Add(currentSniffFile);

                try
                {
                    var sf = new SniffFile(file, Settings.DumpFormat, Tuple.Create(++count, files.Count));
                    sf.ProcessFile();
                }
                catch (IOException ex)
                {
                    Console.WriteLine($"Can't process {file}. Skipping. Message: {ex.Message}");
                }

                // needs to be after processing
                sniffFileBuilds.Add(ClientVersion.BuildInt);
            }

            if (!string.IsNullOrWhiteSpace(Settings.SQLFileName) && Settings.DumpFormatWithSQL())
            {
                Builder.DumpSQL("Dumping global sql", Settings.SQLFileName, SniffFile.GetHeader("multi", true));

                if (File.Exists(Settings.SQLFileName))
                {
                    using (StreamWriter sw = File.AppendText(Settings.SQLFileName))
                    {
                        string query = "INSERT INTO `sniff_file` (`id`, `build`, `author`, `name`) VALUES" + System.Environment.NewLine;
                        for (int i = 0; i < sniffFileNames.Count; i++)
                        {
                            if (i != 0)
                                query += "," + System.Environment.NewLine;
                            query += "(@SNIFFID+" + i + ", " + sniffFileBuilds[i].ToString() + ", '" + MySql.Data.MySqlClient.MySqlHelper.EscapeString(Settings.AuthorName) + "', '" + MySql.Data.MySqlClient.MySqlHelper.EscapeString(sniffFileNames[i]) + "')";
                        }
                        query += ";" + System.Environment.NewLine;
                        sw.WriteLine(query);
                    }
                }
            }

            if (Settings.DumpFormat == Enums.DumpFormatType.ConnectionIndexesMulti)
            {
                using (var writer = new StreamWriter($"{Utilities.FormattedDateTimeForFiles()}_connidxs.txt"))
                {
                    var groups = opcodeConnIdxSet
                        .GroupBy(pair => pair.First)
                        .OrderBy(group => group.Key);

                    foreach (var group in groups)
                    {
                        writer.Write("{0,-50}: ", group.Key);

                        var indices = group
                            .Select(pair => pair.Second)
                            .OrderBy(idx => idx)
                            .ToList();

                        for (var i = 0; i < indices.Count; i++)
                        {
                            var idx = indices[i];

                            writer.Write("{0} ({1}{2})",
                                idx,
                                (idx & 1) != 0 ? "INSTANCE" : "REALM",
                                (idx & 2) != 0 ? "_NEW" : "");

                            if (i != indices.Count - 1)
                                writer.Write(", ");
                        }

                        writer.WriteLine();
                    }
                }
            }
                
            var processTime = DateTime.Now.Subtract(processStartTime);
            Trace.WriteLine($"Processing {files.Count} sniffs took { processTime.ToFormattedString() }.");

            SQLConnector.Disconnect();
            SSHTunnel.Disconnect();

            if (Settings.LogErrors)
                Logger.WriteErrors();

            Trace.Listeners.Remove("ConsoleMirror");

            EndPrompt();
        }

        private static void EndPrompt(bool forceKey = false)
        {
            if (Settings.ShowEndPrompt || forceKey)
            {
                Console.WriteLine("Press any key to continue.");
                Console.ReadKey();
                Console.WriteLine();
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Error: No files selected to be parsed.");
            Console.WriteLine("Usage: Drag a file, or group of files on the executable to parse it.");
            Console.WriteLine("Command line usage: WowPacketParser.exe [--ConfigFile path --Option1 value1 ...] filetoparse1 ...");
            Console.WriteLine("--ConfigFile path - file to read config from, default: WowPacketParser.exe.config.");
            Console.WriteLine("--Option1 value1 - override Option1 setting from config file with value1.");
            Console.WriteLine("Configuration: Modify WowPacketParser.exe.config file.");
            EndPrompt(true);
        }

        private static void SetUpWindowTitle()
        {
            Console.Title = "WowPacketParser";
        }

        public static void SetUpConsole()
        {

            Trace.Listeners.Clear();

            using (ConsoleTraceListener consoleListener = new ConsoleTraceListener(true))
                Trace.Listeners.Add(consoleListener);

            if (Settings.ParsingLog)
            {
                using (TextWriterTraceListener fileListener = new TextWriterTraceListener($"{Utilities.FormattedDateTimeForFiles()}_log.txt"))
                {
                    fileListener.Name = "ConsoleMirror";
                    Trace.Listeners.Add(fileListener);
                }
            }

            Trace.AutoFlush = true;
        }
    }
}
