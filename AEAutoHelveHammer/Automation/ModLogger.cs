using System;
using System.IO;
using System.Linq;
using Vintagestory.API.Server;

namespace AEAutoHelveHammer.Smithing
{
    public class ModLogger
    {
        private string logFilePath;
        private ICoreServerAPI sapi;
        private bool logToConsole = true;
        private static readonly int MAX_LOG_FILES = 5; // Хранить только 5 последних логов
        
        public ModLogger(ICoreServerAPI api, string modName)
        {
            sapi = api;
            
            // Создаем путь к лог-файлу
            string dataPath = api.GetType().GetProperty("DataPath")?.GetValue(api)?.ToString() 
                              ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "VintagestoryData");
            
            string logDir = Path.Combine(dataPath, "Logs", modName);
            
            if (!Directory.Exists(logDir))
            {
                Directory.CreateDirectory(logDir);
            }
            
            // Очистка старых лог-файлов
            CleanupOldLogs(logDir);
            
            string timestamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            logFilePath = Path.Combine(logDir, $"{modName}_{timestamp}.log");
            
            // Записываем заголовок
            File.WriteAllText(logFilePath, $"=== {modName} Log Started at {DateTime.Now} ===\n\n");
            
            Log($"ModLogger initialized. Log file: {logFilePath}");
        }
        
        private void CleanupOldLogs(string logDir)
        {
            try
            {
                var logFiles = Directory.GetFiles(logDir, "*.log")
                                         .OrderByDescending(f => File.GetCreationTime(f))
                                         .ToList();
                
                // Удаляем файлы, кроме MAX_LOG_FILES последних
                foreach (var file in logFiles.Skip(MAX_LOG_FILES))
                {
                    try
                    {
                        File.Delete(file);
                        Console.WriteLine($"[AEAutoHelveHammer] Deleted old log: {Path.GetFileName(file)}");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[AEAutoHelveHammer] Error deleting old log {file}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AEAutoHelveHammer] Error during log cleanup: {ex.Message}");
            }
        }
        
        public void Log(string message)
        {
            string timestamp = DateTime.Now.ToString("HH:mm:ss.fff");
            string logMessage = $"[{timestamp}] {message}";
            
            // Записываем в файл
            try
            {
                File.AppendAllText(logFilePath, logMessage + "\n");
            }
            catch (Exception ex)
            {
                // Если не можем записать в файл, хотя бы в консоль
                sapi.Logger.Notification($"[AEAutoHelveHammer] Ошибка записи в лог-файл: {ex.Message}");
            }
            
            // Дублируем в консоль, если нужно
            if (logToConsole)
            {
                sapi.Logger.Notification(logMessage);
            }
        }
        
        public void LogToFileOnly(string message)
        {
            string timestamp = DateTime.Now.ToString("HH:mm:ss.fff");
            string logMessage = $"[{timestamp}] {message}";
            
            try
            {
                File.AppendAllText(logFilePath, logMessage + "\n");
            }
            catch { }
        }
        
        public void SetLogToConsole(bool enabled)
        {
            logToConsole = enabled;
        }
    }
}
