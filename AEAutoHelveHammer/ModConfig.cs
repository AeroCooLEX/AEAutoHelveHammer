using System.Collections.Generic;
using System.IO;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Newtonsoft.Json.Linq;

namespace AEAutoHelveHammer
{
    public class ModConfig
    {
        // Основные настройки
        public bool EnableMod { get; set; } = true;
        public bool AllWorkable { get; set; } = false; // Если true, игнорирует списки и разрешает всё
        public bool DefaultWorkable { get; set; } = true; // Значение по умолчанию, если предмет не найден в списках
        
        // Списки для точной настройки (работают как Whitelist/Blacklist)
        public List<string> AlwaysWorkableItems { get; set; } = new List<string>(); // Всегда разрешённые коды предметов
        public List<string> NeverWorkableItems { get; set; } = new List<string>();  // Всегда запрещённые коды предметов
        
        // Название атрибута для проверки (можно оставить для совместимости)
        public string AttributeName { get; set; } = "availabilityofforging";

        public static ModConfig Load(ICoreAPI api)
        {
            ModConfig config = new ModConfig();
            
            try
            {
                string configPath = Path.Combine(api.GetOrCreateDataPath("ModConfig"), "AEAutoHelveHammer.json");
                
                if (File.Exists(configPath))
                {
                    string json = File.ReadAllText(configPath);
                    var jsonObject = JsonObject.FromJson(json);
                    config = jsonObject.AsObject<ModConfig>() ?? new ModConfig();
                }
                else
                {
                    config.Save(api);
                }
            }
            catch
            {
                config = new ModConfig();
            }
            
            return config;
        }

        public void Save(ICoreAPI api)
        {
            try
            {
                string configPath = Path.Combine(api.GetOrCreateDataPath("ModConfig"), "AEAutoHelveHammer.json");
                var jObject = JObject.FromObject(this);
                var jsonObject = new JsonObject(jObject);
                File.WriteAllText(configPath, jsonObject.ToString());
            }
            catch { }
        }
    }
}
