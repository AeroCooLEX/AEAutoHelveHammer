using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.API.MathTools;
using Vintagestory.API.Config;
using Vintagestory.API.Util;
using AEAutoHelveHammer.Smithing;

namespace AEAutoHelveHammer.Automation
{
    public static class AutoHelveHammer
    {
        private static ICoreServerAPI? serverApi;
        private static Type? helveHammerType;
        private static Type? anvilType;
        private static Type? smithingRecipeType;
        private static Type? layeredVoxelRecipeType;
        private static FieldInfo? hammerStackField;
        private static FieldInfo? anvilPosField;
        private static FieldInfo? targetAnvilField;
        private static FieldInfo? anvilWorkItemStackField;
        private static FieldInfo? anvilSelectedRecipeIdField;
        private static FieldInfo? anvilVoxelsField;
        private static FieldInfo? hammerAccumHitsField;
        private static FieldInfo? hammerObstructedField;
        private static FieldInfo? hammerMptoggleField;
        private static PropertyInfo? mptoggleGearedRatioProperty;
        private static PropertyInfo? mptoggleNetworkProperty;
        private static FieldInfo? networkSpeedField;
        
        private static object? recipeRegistry;
        private static FieldInfo? recipesField;
        private static FieldInfo? patternField;
        private static FieldInfo? recipeOutputField;
        private static FieldInfo? recipeVoxelsField;
        private static FieldInfo? recipeIngredientsField;
        
        private static long listenerId;
        private static int tickCounter = 0;
        private static bool initialized = false;
        private static long initDelayListenerId;
        
        private static AutoSmithingSystem? smithingSystem;
        private static ModLogger? modLogger;
        
        private static Dictionary<BlockPos, string> lastItems = new Dictionary<BlockPos, string>();
        private static Dictionary<BlockPos, string> lastResults = new Dictionary<BlockPos, string>();
        private static Dictionary<BlockPos, int> lastRecipeIds = new Dictionary<BlockPos, int>();
        private static Dictionary<BlockPos, float> lastAccumHits = new Dictionary<BlockPos, float>();
        private static Dictionary<BlockPos, int> lastHitTicks = new Dictionary<BlockPos, int>();
        private static Dictionary<BlockPos, long> lastWarningTime = new Dictionary<BlockPos, long>();
        
        private static ModConfig? config;

        private static Dictionary<BlockPos, BlockEntity> activeHammers = new Dictionary<BlockPos, BlockEntity>();
        private static long lastScanTime = 0;
        private const long SCAN_INTERVAL_MS = 5000;

        public static void InitializeConfig(ModConfig modConfig)
        {
            config = modConfig;
            modLogger?.Log($"Config initialized. AllWorkable: {config.AllWorkable}, DefaultWorkable: {config.DefaultWorkable}");
        }

        public static void RegisterHelveHammerListener(ICoreAPI api)
        {
            serverApi = api as ICoreServerAPI;
            if (serverApi == null) return;

            serverApi.Logger.Notification("[AEAutoHelveHammer] ===== REGISTERED =====");
            
            modLogger = new ModLogger(serverApi, "AEAutoHelveHammer");
            modLogger.Log("ModLogger initialized");
            
            // Регистрируем обработчик сетевых пакетов для диагностики
            try
            {
                serverApi.Network.RegisterChannel("aeautohelvehammer")
                    .RegisterMessageType(typeof(SelectRecipePacket))
                    .SetMessageHandler<SelectRecipePacket>(OnSelectRecipePacket);
                
                modLogger.Log("Network channel registered for packet logging");
            }
            catch (Exception ex)
            {
                modLogger.Log($"Failed to register network channel: {ex.Message}");
            }
            
            TryFindHelveHammerType();
            
            if (helveHammerType == null)
            {
                initDelayListenerId = serverApi.Event.RegisterGameTickListener((dt) => {
                    TryFindHelveHammerType();
                    if (helveHammerType != null || initialized)
                    {
                        serverApi.Event.UnregisterGameTickListener(initDelayListenerId);
                    }
                }, 5000);
            }
        }

        // Обработчик пакетов выбора рецепта - ДИАГНОСТИКА
        private static void OnSelectRecipePacket(IServerPlayer player, SelectRecipePacket packet)
        {
            try
            {
                modLogger?.Log($"\n=== ПОЛУЧЕН ПАКЕТ ВЫБОРА РЕЦЕПТА ===");
                modLogger?.Log($"Игрок: {player?.PlayerName}");
                modLogger?.Log($"ID рецепта от клиента: {packet?.RecipeId}");
                
                if (player?.Entity?.Pos == null) return;
                
                BlockPos playerPos = player.Entity.Pos.AsBlockPos;
                modLogger?.Log($"Позиция игрока: {playerPos}");
                
                // Ищем ближайшую наковальню
                var blockAccessor = serverApi?.World.BlockAccessor;
                if (blockAccessor == null) return;
                
                for (int dx = -5; dx <= 5; dx++)
                {
                    for (int dy = -3; dy <= 3; dy++)
                    {
                        for (int dz = -5; dz <= 5; dz++)
                        {
                            var pos = new BlockPos(playerPos.X + dx, playerPos.Y + dy, playerPos.Z + dz);
                            var be = blockAccessor.GetBlockEntity(pos);
                            if (be != null && anvilType != null && anvilType.IsAssignableFrom(be.GetType()))
                            {
                                // Нашли наковальню
                                modLogger?.Log($"Найдена наковальня в {pos}");
                                
                                // Получаем текущий ID из наковальни
                                if (anvilSelectedRecipeIdField != null)
                                {
                                    var currentId = anvilSelectedRecipeIdField.GetValue(be);
                                    int anvilId = currentId != null ? (int)currentId : -1;
                                    modLogger?.Log($"Текущий ID в наковальне: {anvilId}");
                                    
                                    if (anvilId != packet?.RecipeId)
                                    {
                                        modLogger?.Log($"⚠️ РАССИНХРОНИЗАЦИЯ! В наковальне ID {anvilId}, клиент прислал {packet?.RecipeId}");
                                        
                                        // Исправляем - устанавливаем ID из пакета в наковальню
                                        anvilSelectedRecipeIdField.SetValue(be, packet?.RecipeId ?? -1);
                                        modLogger?.Log($"✅ ID в наковальне исправлен на {packet?.RecipeId}");
                                        
                                        // Помечаем наковальню как измененную
                                        MarkAnvilDirty(be);
                                    }
                                }
                                
                                // Получаем workItem с наковальни
                                if (anvilWorkItemStackField != null)
                                {
                                    var workItem = anvilWorkItemStackField.GetValue(be) as ItemStack;
                                    if (workItem != null)
                                    {
                                        modLogger?.Log($"WorkItem на наковальне: {workItem.Collectible?.Code}");
                                        
                                        // Получаем рецепт по ID
                                        var recipe = GetRecipeById(packet?.RecipeId ?? -1);
                                        if (recipe != null)
                                        {
                                            var jsonOutput = recipeOutputField?.GetValue(recipe) as JsonItemStack;
                                            if (jsonOutput?.ResolvedItemstack != null)
                                            {
                                                string recipeCode = jsonOutput.ResolvedItemstack.Collectible.Code.ToString();
                                                string recipeName = jsonOutput.ResolvedItemstack.GetName();
                                                modLogger?.Log($"Рецепт #{packet?.RecipeId}: {recipeCode} -> {recipeName}");
                                            }
                                        }
                                    }
                                }
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                modLogger?.Log($"Error in OnSelectRecipePacket: {ex.Message}");
            }
        }

        // Вспомогательный метод для пометки наковальни как измененной
        private static void MarkAnvilDirty(object anvil)
        {
            try
            {
                var markDirtyMethod = anvil.GetType().GetMethod("MarkDirty", new Type[] { typeof(bool), typeof(IPlayer) });
                if (markDirtyMethod != null)
                {
                    markDirtyMethod.Invoke(anvil, new object[] { true, null });
                }
                else
                {
                    markDirtyMethod = anvil.GetType().GetMethod("MarkDirty", Type.EmptyTypes);
                    if (markDirtyMethod != null)
                    {
                        markDirtyMethod.Invoke(anvil, null);
                    }
                }
                
                BlockPos? pos = anvil.GetType().GetProperty("Pos")?.GetValue(anvil) as BlockPos;
                if (pos != null)
                {
                    serverApi?.World.BlockAccessor.MarkBlockDirty(pos);
                    serverApi?.World.BlockAccessor.MarkBlockModified(pos);
                }
            }
            catch (Exception ex)
            {
                modLogger?.Log($"Ошибка MarkAnvilDirty: {ex.Message}");
            }
        }

        // Вспомогательный метод для получения рецепта по ID
        private static object? GetRecipeById(int recipeId)
        {
            if (recipeId < 0 || recipesField == null || recipeRegistry == null) return null;
            
            try
            {
                var recipes = recipesField.GetValue(recipeRegistry) as IList;
                if (recipes != null && recipeId >= 0 && recipeId < recipes.Count)
                {
                    return recipes[recipeId];
                }
            }
            catch (Exception ex)
            {
                modLogger?.Log($"Error getting recipe by ID {recipeId}: {ex.Message}");
            }
            return null;
        }

        // НОВЫЙ МЕТОД: Отслеживание изменений ID в наковальне
        private static void WatchAnvilRecipeId(BlockPos pos, object anvil, string context)
        {
            if (anvilSelectedRecipeIdField == null) return;
            
            var value = anvilSelectedRecipeIdField.GetValue(anvil);
            int currentId = value != null ? (int)value : -1;
            
            // Сравниваем с последним известным значением для этой наковальни
            if (lastRecipeIds.TryGetValue(pos, out int lastId) && lastId != currentId)
            {
                modLogger?.Log($"⚡ ИЗМЕНЕНИЕ ID в наковальне {pos} [{context}]: {lastId} -> {currentId}");
                
                // Если ID изменился, показываем что за рецепт
                if (currentId >= 0)
                {
                    string recipeName = GetRecipeOutputName(currentId);
                    modLogger?.Log($"  → Новый рецепт: {recipeName}");
                }
            }
            
            lastRecipeIds[pos] = currentId;
        }

        private static void TryFindHelveHammerType()
        {
            if (serverApi == null || initialized) return;

            try
            {
                Assembly? survivalMod = null;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (assembly.FullName != null && assembly.FullName.Contains("VSSurvivalMod"))
                    {
                        survivalMod = assembly;
                        modLogger?.Log($"Found VSSurvivalMod: {assembly.FullName}");
                        break;
                    }
                }

                if (survivalMod == null)
                {
                    modLogger?.Log("VSSurvivalMod not found!");
                    return;
                }

                helveHammerType = survivalMod.GetType("Vintagestory.GameContent.Mechanics.BEHelveHammer");
                anvilType = survivalMod.GetType("Vintagestory.GameContent.BlockEntityAnvil");
                smithingRecipeType = survivalMod.GetType("Vintagestory.GameContent.SmithingRecipe");
                
                modLogger?.Log($"Found type {helveHammerType?.FullName}");
                modLogger?.Log($"Found anvil type: {anvilType?.FullName ?? "null"}");
                modLogger?.Log($"Found smithing recipe type: {smithingRecipeType?.FullName ?? "null"}");

                if (helveHammerType != null)
                {
                    var fields = helveHammerType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    foreach (var field in fields)
                    {
                        if (field.Name == "hammerStack") hammerStackField = field;
                        else if (field.Name == "anvilPos") anvilPosField = field;
                        else if (field.Name == "targetAnvil") targetAnvilField = field;
                        else if (field.Name == "accumHits") hammerAccumHitsField = field;
                        else if (field.Name == "obstructed") hammerObstructedField = field;
                        else if (field.Name == "mptoggle") hammerMptoggleField = field;
                    }

                    if (hammerMptoggleField != null)
                    {
                        var mptoggleType = hammerMptoggleField.FieldType;
                        mptoggleGearedRatioProperty = mptoggleType.GetProperty("GearedRatio", 
                            BindingFlags.Public | BindingFlags.Instance);
                        mptoggleNetworkProperty = mptoggleType.GetProperty("Network", 
                            BindingFlags.Public | BindingFlags.Instance);
                        
                        if (mptoggleNetworkProperty != null)
                        {
                            var networkType = mptoggleNetworkProperty.PropertyType;
                            networkSpeedField = networkType.GetField("speed", 
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        }
                    }
                }

                if (anvilType != null)
                {
                    var anvilFields = anvilType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    foreach (var field in anvilFields)
                    {
                        if (field.Name == "workItemStack") anvilWorkItemStackField = field;
                        else if (field.Name == "SelectedRecipeId") anvilSelectedRecipeIdField = field;
                        else if (field.Name == "Voxels") anvilVoxelsField = field;
                    }
                    
                    modLogger?.Log($"Found anvil fields - workItemStack: {anvilWorkItemStackField != null}, SelectedRecipeId: {anvilSelectedRecipeIdField != null}, Voxels: {anvilVoxelsField != null}");
                }

                if (serverApi.World != null)
                {
                    var worldType = serverApi.World.GetType();
                    var recipeRegistriesField = worldType.GetField("recipeRegistries", 
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    
                    if (recipeRegistriesField != null)
                    {
                        var recipeRegistries = recipeRegistriesField.GetValue(serverApi.World) as IDictionary;
                        
                        if (recipeRegistries != null)
                        {
                            foreach (var key in recipeRegistries.Keys)
                            {
                                if (key == null) continue;
                                string keyStr = key.ToString() ?? "";
                                if (keyStr.ToLowerInvariant() == "smithing" || keyStr.ToLowerInvariant().Contains("smithing"))
                                {
                                    recipeRegistry = recipeRegistries[key];
                                    modLogger?.Log($"Found Smithing registry with key: {key}");
                                    break;
                                }
                            }
                        }
                    }
                    
                    if (recipeRegistry != null)
                    {
                        recipesField = recipeRegistry.GetType().GetField("Recipes") ?? 
                                      recipeRegistry.GetType().GetField("recipes");
                        
                        if (recipesField != null)
                        {
                            var recipes = recipesField.GetValue(recipeRegistry) as IList;
                            modLogger?.Log($"Found {recipes?.Count ?? 0} smithing recipes");
                        }
                        
                        if (smithingRecipeType != null)
                        {
                            layeredVoxelRecipeType = smithingRecipeType.BaseType;
                            
                            if (layeredVoxelRecipeType != null)
                            {
                                modLogger?.Log($"Base type of SmithingRecipe: {layeredVoxelRecipeType.Name}");
                                
                                recipeOutputField = layeredVoxelRecipeType.GetField("Output", 
                                    BindingFlags.Public | BindingFlags.Instance);
                                
                                if (recipeOutputField == null)
                                {
                                    recipeOutputField = layeredVoxelRecipeType.GetField("output",
                                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                }
                                
                                if (recipeOutputField != null)
                                {
                                    modLogger?.Log($"Found Output field in {layeredVoxelRecipeType.Name} of type {recipeOutputField.FieldType.Name}");
                                }
                                
                                recipeVoxelsField = layeredVoxelRecipeType.GetField("Voxels", 
                                    BindingFlags.Public | BindingFlags.Instance);
                                
                                if (recipeVoxelsField != null)
                                {
                                    modLogger?.Log($"Found Voxels field in {layeredVoxelRecipeType.Name}");
                                }
                                
                                recipeIngredientsField = layeredVoxelRecipeType.GetField("Ingredients", 
                                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                    
                                if (recipeIngredientsField == null)
                                {
                                    recipeIngredientsField = layeredVoxelRecipeType.GetField("ingredients",
                                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                }
                                
                                if (recipeIngredientsField != null)
                                {
                                    modLogger?.Log($"Found Ingredients array field in {layeredVoxelRecipeType.Name}");
                                }
                            }
                            
                            var currentType = smithingRecipeType;
                            while (currentType != null && patternField == null)
                            {
                                patternField = currentType.GetField("Pattern", 
                                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) ??
                                              currentType.GetField("pattern", 
                                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                currentType = currentType.BaseType;
                            }
                        }
                    }
                }

                if (recipeRegistry != null && recipesField != null && recipeVoxelsField != null && 
                    recipeOutputField != null && recipeIngredientsField != null && modLogger != null)
                {
                    smithingSystem = new AutoSmithingSystem(serverApi, recipeRegistry, recipesField, 
                                                            recipeVoxelsField, recipeOutputField, 
                                                            recipeIngredientsField, modLogger);
                    modLogger?.Log("AutoSmithingSystem initialized with Voxels and Ingredients fields");
                }
                else
                {
                    modLogger?.Log("WARNING: Could not initialize AutoSmithingSystem - missing dependencies:");
                    if (recipeRegistry == null) modLogger?.Log("- recipeRegistry is null");
                    if (recipesField == null) modLogger?.Log("- recipesField is null");
                    if (recipeVoxelsField == null) modLogger?.Log("- recipeVoxelsField is null");
                    if (recipeOutputField == null) modLogger?.Log("- recipeOutputField is null");
                    if (recipeIngredientsField == null) modLogger?.Log("- recipeIngredientsField is null");
                    if (modLogger == null) modLogger?.Log("- modLogger is null");
                }

                initialized = true;
                listenerId = serverApi.Event.RegisterGameTickListener(OnGameTick, 25);
                
                modLogger?.Log("===== INITIALIZED =====");
            }
            catch (Exception ex)
            {
                modLogger?.Log($"Error: {ex.Message}");
                modLogger?.Log($"Stack trace: {ex.StackTrace}");
            }
        }

        private static string GetRecipeOutputName(int recipeId)
        {
            if (recipeId < 0) return "не выбрано";
            
            try
            {
                if (recipesField != null && recipeRegistry != null && recipeOutputField != null)
                {
                    var recipes = recipesField.GetValue(recipeRegistry) as IList;
                    if (recipes != null && recipeId >= 0 && recipeId < recipes.Count)
                    {
                        var recipe = recipes[recipeId];
                        if (recipe != null)
                        {
                            var jsonOutput = recipeOutputField.GetValue(recipe) as JsonItemStack;
                            if (jsonOutput?.ResolvedItemstack != null)
                            {
                                string itemName = jsonOutput.ResolvedItemstack.GetName();
                                modLogger?.LogToFileOnly($"Recipe #{recipeId} name: '{itemName}'");
                                return itemName;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                modLogger?.LogToFileOnly($"Error getting recipe name for #{recipeId}: {ex.Message}");
            }
            
            return $"рецепт #{recipeId}";
        }

        private static string GetRecipeOutputCode(ItemStack workItem)
        {
            if (workItem?.Attributes == null) return "";
            
            int recipeId = workItem.Attributes.GetInt("selectedRecipeId", -1);
            if (recipeId < 0) return "";
            
            try
            {
                if (recipesField != null && recipeRegistry != null && recipeOutputField != null)
                {
                    var recipes = recipesField.GetValue(recipeRegistry) as IList;
                    if (recipes != null && recipeId >= 0 && recipeId < recipes.Count)
                    {
                        var recipe = recipes[recipeId];
                        if (recipe != null)
                        {
                            var jsonOutput = recipeOutputField.GetValue(recipe) as JsonItemStack;
                            if (jsonOutput?.ResolvedItemstack?.Collectible?.Code != null)
                            {
                                return jsonOutput.ResolvedItemstack.Collectible.Code.ToString();
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                modLogger?.LogToFileOnly($"Error getting recipe output code for #{recipeId}: {ex.Message}");
            }
            return "";
        }

        private static bool IsItemAllowedByConfig(ItemStack workItemStack, BlockPos anvilPos, string recipeName)
        {
            if (config == null || !config.EnableMod) return true;
            if (config.AllWorkable) return true;
            
            if (workItemStack?.Collectible?.Code == null) return config.DefaultWorkable;
            
            string workItemCode = workItemStack.Collectible.Code.ToString();
            string recipeOutputCode = GetRecipeOutputCode(workItemStack);
            
            modLogger?.LogToFileOnly($"Checking: workItem={workItemCode}, recipe={recipeOutputCode}, name={recipeName}");
            
            foreach (string pattern in config.NeverWorkableItems)
            {
                if (MatchesPattern(workItemCode, pattern) || MatchesPattern(recipeOutputCode, pattern))
                {
                    modLogger?.LogToFileOnly($"Item {workItemCode} or recipe {recipeOutputCode} matches blacklist pattern {pattern}. Forging denied.");
                    SendWarningToPlayer(anvilPos, workItemStack, recipeOutputCode);
                    return false;
                }
            }
            
            foreach (string pattern in config.AlwaysWorkableItems)
            {
                if (MatchesPattern(workItemCode, pattern) || MatchesPattern(recipeOutputCode, pattern))
                {
                    modLogger?.LogToFileOnly($"Item {workItemCode} or recipe {recipeOutputCode} matches whitelist pattern {pattern}. Forging allowed.");
                    return true;
                }
            }
            
            return config.DefaultWorkable;
        }

        private static void SendWarningToPlayer(BlockPos anvilPos, ItemStack workItem, string recipeCode)
        {
            if (serverApi == null) return;
            
            long currentTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (lastWarningTime.TryGetValue(anvilPos, out long lastTime) && currentTime - lastTime < 5)
            {
                return;
            }
            lastWarningTime[anvilPos] = currentTime;
            
            foreach (var player in serverApi.World.AllOnlinePlayers)
            {
                if (player?.Entity?.Pos == null) continue;
                
                double distance = player.Entity.Pos.DistanceTo(anvilPos.ToVec3d().Add(0.5, 0.5, 0.5));
                if (distance < 15)
                {
                    string itemName = workItem.GetName();
                    string message = $"[AEAutoHelveHammer] §cЗапрещено конфигом:§r {itemName}";
                    
                    if (!string.IsNullOrEmpty(recipeCode))
                    {
                        string recipeName = recipeCode.Replace("game:", "").Replace("-", " ");
                        message += $" (попытка выковать {recipeName})";
                    }
                    
                    serverApi.SendMessage(player, GlobalConstants.GeneralChatGroup, message, EnumChatType.Notification);
                    break;
                }
            }
        }

        private static bool MatchesPattern(string code, string pattern)
        {
            if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(pattern)) return false;
            
            if (pattern.Contains('*'))
            {
                string cleanPattern = pattern.Replace("*", "");
                if (pattern.EndsWith("*") && pattern.StartsWith("*"))
                {
                    return code.Contains(cleanPattern);
                }
                else if (pattern.EndsWith("*"))
                {
                    return code.StartsWith(cleanPattern);
                }
                else if (pattern.StartsWith("*"))
                {
                    return code.EndsWith(cleanPattern);
                }
            }
            return code == pattern;
        }

        private static string GetResultFromMetal(string metal)
        {
            return metal.ToLowerInvariant() switch
            {
                "iron" => "железный инструмент",
                "copper" => "медный инструмент",
                "tinbronze" => "оловянно-бронзовый инструмент",
                "bismuthbronze" => "висмутово-бронзовый инструмент",
                "blackbronze" => "чернобронзовый инструмент",
                "steel" => "стальной инструмент",
                "meteoriciron" => "метеоритное железо инструмент",
                "gold" => "золотой инструмент",
                "silver" => "серебряный инструмент",
                "lead" => "свинцовый инструмент",
                "tin" => "оловянный инструмент",
                "zinc" => "цинковый инструмент",
                "molybdochalkos" => "молибдохалкос инструмент",
                _ => $"{metal} инструмент"
            };
        }

        private static string[][]? GetRecipePattern(object recipe)
        {
            if (recipe == null || patternField == null) return null;
            try { return patternField.GetValue(recipe) as string[][]; } catch { return null; }
        }

        private static string GetWorkItemInfo(BlockEntity anvil)
        {
            try
            {
                int recipeId = -1;
                if (anvilSelectedRecipeIdField != null)
                {
                    var value = anvilSelectedRecipeIdField.GetValue(anvil);
                    if (value != null) recipeId = (int)value;
                }
                
                if (anvilWorkItemStackField != null)
                {
                    var stack = anvilWorkItemStackField.GetValue(anvil) as ItemStack;
                    if (stack?.Collectible != null)
                    {
                        string itemName = stack.Collectible.Code?.ToString() ?? "unknown";
                        string displayName = stack.GetName();
                        string metal = "unknown";
                        
                        if (itemName.Contains("workitem-"))
                        {
                            metal = itemName.Replace("workitem-", "").Replace("game:", "");
                            
                            if (recipeId >= 0)
                            {
                                string recipeName = GetRecipeOutputName(recipeId);
                                return $"{stack.StackSize}x {displayName} -> куется: {recipeName}";
                            }
                            else
                            {
                                return $"{stack.StackSize}x {displayName} -> будет: {GetResultFromMetal(metal)}";
                            }
                        }
                        else if (itemName.Contains("ingot-"))
                        {
                            metal = itemName.Replace("ingot-", "").Replace("game:", "");
                            return $"{stack.StackSize}x {displayName} -> слиток (нужно нагреть)";
                        }
                    }
                }
                
                return "пусто";
            }
            catch (Exception ex)
            {
                return $"ошибка: {ex.Message}";
            }
        }

        private static bool HasItemInAnvil(BlockEntity? anvil)
        {
            if (anvil == null) return false;
            try
            {
                if (anvilWorkItemStackField != null)
                {
                    var stack = anvilWorkItemStackField.GetValue(anvil) as ItemStack;
                    if (stack?.Collectible != null) return true;
                }
                if (anvilSelectedRecipeIdField != null)
                {
                    var value = anvilSelectedRecipeIdField.GetValue(anvil);
                    if (value != null) return (int)value >= 0;
                }
            }
            catch { }
            return false;
        }

        private static float GetNetworkSpeed(object hammer)
        {
            if (hammer == null) return 0;
            try
            {
                if (hammerMptoggleField == null) return 0;
                
                var mptoggle = hammerMptoggleField.GetValue(hammer);
                if (mptoggle == null) return 0;
                
                float gearedRatio = 1f;
                if (mptoggleGearedRatioProperty != null)
                    gearedRatio = (float)mptoggleGearedRatioProperty.GetValue(mptoggle);
                
                object? network = null;
                if (mptoggleNetworkProperty != null)
                    network = mptoggleNetworkProperty.GetValue(mptoggle);
                
                if (network == null || networkSpeedField == null) return 0;
                
                float networkSpeed = Math.Abs((float)networkSpeedField.GetValue(network));
                return networkSpeed * gearedRatio;
            }
            catch
            {
                return 0;
            }
        }

        private static int GetMinHitInterval(float speed)
        {
            if (speed < 0.3f) return 3;
            if (speed < 0.6f) return 2;
            if (speed < 1.0f) return 1;
            return 0;
        }

        private static bool ShouldHammerHitByAccumHits(object hammer, BlockPos pos, float speed)
        {
            if (hammer == null || hammerAccumHitsField == null) return false;
            
            try
            {
                if (hammerObstructedField != null)
                {
                    bool obstructed = (bool)hammerObstructedField.GetValue(hammer);
                    if (obstructed) return false;
                }
                
                float currentAccumHits = (float)hammerAccumHitsField.GetValue(hammer);
                lastAccumHits.TryGetValue(pos, out float previousAccumHits);
                lastAccumHits[pos] = currentAccumHits;
                
                if (previousAccumHits > currentAccumHits + 0.3f)
                {
                    lastHitTicks.TryGetValue(pos, out int lastHitTick);
                    int minInterval = GetMinHitInterval(speed);
                    
                    if (tickCounter - lastHitTick > minInterval)
                    {
                        lastHitTicks[pos] = tickCounter;
                        return true;
                    }
                }
                
                return false;
            }
            catch
            {
                return false;
            }
        }

        private static void ScanForActiveHammers()
        {
            if (serverApi == null || helveHammerType == null) return;
            
            activeHammers.Clear();
            var world = serverApi.World;
            var blockAccessor = world.BlockAccessor;
            
            foreach (var player in world.AllOnlinePlayers)
            {
                if (player?.Entity?.Pos == null) continue;
                
                var playerPos = player.Entity.Pos.AsBlockPos;
                int radius = 20;
                
                for (int dx = -radius; dx <= radius; dx++)
                {
                    for (int dy = -10; dy <= 10; dy++)
                    {
                        for (int dz = -radius; dz <= radius; dz++)
                        {
                            var pos = new BlockPos(
                                playerPos.X + dx, 
                                playerPos.Y + dy, 
                                playerPos.Z + dz
                            );
                            
                            var be = blockAccessor.GetBlockEntity(pos);
                            if (be == null) continue;
                            
                            if (helveHammerType.IsAssignableFrom(be.GetType()))
                            {
                                activeHammers[pos] = be;
                            }
                        }
                    }
                }
            }
            
            modLogger?.LogToFileOnly($"Scan complete. Found {activeHammers.Count} active hammers.");
        }

        private static void ProcessHammer(BlockPos pos, BlockEntity be)
        {
            try
            {
                BlockEntity? anvil = null;
                
                if (targetAnvilField != null)
                    anvil = targetAnvilField.GetValue(be) as BlockEntity;
                
                if (anvil == null && anvilPosField != null)
                {
                    var anvilPos = anvilPosField.GetValue(be) as BlockPos;
                    if (anvilPos != null)
                        anvil = serverApi?.World.BlockAccessor.GetBlockEntity(anvilPos);
                }

                if (anvil != null)
                {
                    // ОТСЛЕЖИВАЕМ ИЗМЕНЕНИЯ ID В НАЧАЛЕ
                    WatchAnvilRecipeId(anvil.Pos, anvil, "ProcessHammer-start");
                    
                    string currentItem = GetWorkItemInfo(anvil);
                    
                    int currentRecipeId = -1;
                    if (anvilSelectedRecipeIdField != null)
                    {
                        var value = anvilSelectedRecipeIdField.GetValue(anvil);
                        if (value != null) currentRecipeId = (int)value;
                    }
                    
                    if (currentRecipeId < 0) return;
                    
                    if (anvilWorkItemStackField != null)
                    {
                        var stack = anvilWorkItemStackField.GetValue(anvil) as ItemStack;
                        if (stack != null && currentRecipeId >= 0)
                        {
                            // ПРОВЕРЯЕМ АТРИБУТЫ WORKITEM
                            if (stack.Attributes != null)
                            {
                                int attrRecipeId = stack.Attributes.GetInt("selectedRecipeId", -1);
                                if (attrRecipeId != currentRecipeId && attrRecipeId >= 0)
                                {
                                    modLogger?.Log($"⚠️ РАССИНХРОНИЗАЦИЯ: в workItem ID {attrRecipeId}, в наковальне {currentRecipeId}");
                                }
                            }
                            
                            if (!lastRecipeIds.ContainsKey(anvil.Pos) || lastRecipeIds[anvil.Pos] != currentRecipeId)
                            {
                                string recipeName = GetRecipeOutputName(currentRecipeId);
                                modLogger?.Log($"🔨 Рецепт выбран: {recipeName} в {anvil.Pos} (ID рецепта от сервера: {currentRecipeId})");
                                lastRecipeIds[anvil.Pos] = currentRecipeId;
                                
                                if (config != null && config.EnableMod && smithingSystem != null)
                                {
                                    bool allowed = IsItemAllowedByConfig(stack, anvil.Pos, recipeName);
                                    if (allowed)
                                    {
                                        if (!smithingSystem.HasActiveSession(anvil.Pos))
                                        {
                                            smithingSystem.CreateSession(anvil.Pos, anvil, currentRecipeId, stack);
                                        }
                                    }
                                    else
                                    {
                                        modLogger?.Log($"⛔ Автоковка запрещена для {recipeName}");
                                    }
                                }
                            }
                        }
                    }
                    
                    if (lastItems.TryGetValue(anvil.Pos, out string? lastItem) && lastItem != null)
                    {
                        if (lastItem != currentItem)
                        {
                            if (currentItem != "пусто")
                            {
                                modLogger?.Log($"📦 Новый предмет на наковальне в {anvil.Pos}: {currentItem}");
                            }
                            else
                            {
                                if (lastResults.TryGetValue(anvil.Pos, out string? lastResult) && lastResult != null)
                                {
                                    modLogger?.Log($"✅ Завершена ковка в {anvil.Pos}: создано {lastResult}");
                                    lastResults.Remove(anvil.Pos);
                                }
                                modLogger?.Log($"🗑️ Предмет убран с наковальни в {anvil.Pos}");
                                lastRecipeIds.Remove(anvil.Pos);
                            }
                            lastItems[anvil.Pos] = currentItem;
                        }
                    }
                    else
                    {
                        if (currentItem != "пусто")
                            lastItems[anvil.Pos] = currentItem;
                    }
                    
                    if (HasItemInAnvil(anvil))
                    {
                        if (anvilWorkItemStackField != null)
                        {
                            var stack = anvilWorkItemStackField.GetValue(anvil) as ItemStack;
                            if (stack?.Collectible != null)
                            {
                                string itemName = stack.Collectible.Code?.ToString() ?? "";
                                if (itemName.Contains("workitem-"))
                                {
                                    string metal = itemName.Replace("workitem-", "").Replace("game:", "");
                                    
                                    if (currentRecipeId >= 0)
                                    {
                                        string recipeName = GetRecipeOutputName(currentRecipeId);
                                        lastResults[anvil.Pos] = recipeName;
                                    }
                                    else
                                    {
                                        lastResults[anvil.Pos] = GetResultFromMetal(metal);
                                    }
                                }
                            }
                        }
                        
                        float speed = GetNetworkSpeed(be);
                        
                        if (ShouldHammerHitByAccumHits(be, pos, speed))
                        {
                            if (smithingSystem != null)
                            {
                                smithingSystem.OnHammerHit(anvil.Pos, anvil, tickCounter, speed, lastAccumHits, lastHitTicks);
                            }
                        }
                    }
                    
                    // ОТСЛЕЖИВАЕМ ИЗМЕНЕНИЯ ID В КОНЦЕ
                    WatchAnvilRecipeId(anvil.Pos, anvil, "ProcessHammer-end");
                }
            }
            catch (Exception ex)
            {
                modLogger?.LogToFileOnly($"Error processing hammer at {pos}: {ex.Message}");
            }
        }

        private static void OnGameTick(float dt)
        {
            tickCounter++;
            
            if (serverApi == null || helveHammerType == null) return;
            if (config == null || !config.EnableMod) return;

            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (now - lastScanTime > SCAN_INTERVAL_MS)
                {
                    ScanForActiveHammers();
                    lastScanTime = now;
                }
                
                foreach (var kvp in activeHammers)
                {
                    ProcessHammer(kvp.Key, kvp.Value);
                }
            }
            catch (Exception ex)
            {
                modLogger?.LogToFileOnly($"Error in OnGameTick: {ex.Message}");
            }
        }
    }

    // Класс для пакета выбора рецепта
    public class SelectRecipePacket
    {
        public int RecipeId { get; set; }
    }
}
