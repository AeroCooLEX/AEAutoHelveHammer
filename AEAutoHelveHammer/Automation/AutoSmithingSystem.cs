using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.API.MathTools;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Config;

namespace AEAutoHelveHammer.Smithing
{
    public class AutoSmithingSystem
    {
        private ICoreServerAPI sapi;
        private Dictionary<BlockPos, SmithingSession> activeSessions = new Dictionary<BlockPos, SmithingSession>();
        
        private Dictionary<BlockPos, long> justCompleted = new Dictionary<BlockPos, long>();
        private const long COMPLETION_COOLDOWN_MS = 1000;
        
        private FieldInfo? anvilVoxelsField;
        private FieldInfo? anvilWorkItemStackField;
        private FieldInfo? anvilSelectedRecipeIdField;
        private FieldInfo? anvilMeshAngleField;
        private FieldInfo? anvilRotationField;
        private MethodInfo? anvilCheckIfFinishedMethod;
        private object? recipeRegistry;
        private FieldInfo? recipesField;
        private FieldInfo? recipeVoxelsField;
        private FieldInfo? recipeOutputField;
        private FieldInfo? recipeIngredientsField;
        
        private ModLogger modLogger;
        
        private const int VOXEL_SIZE_X = 16;
        private const int VOXEL_SIZE_Y = 6;
        private const int VOXEL_SIZE_Z = 16;
        private const int VOXEL_TOTAL = 16 * 6 * 16;
        private const int COMPRESSED_SIZE = 384;
        private const int VOXELS_PER_INGOT = 42;

        private Dictionary<int, byte[]> recipeVoxelCache = new Dictionary<int, byte[]>();
        
        public struct VoxelPosition : IEquatable<VoxelPosition>
        {
            public int X, Y, Z;
            public VoxelPosition(int x, int y, int z) { X = x; Y = y; Z = z; }
            public bool Equals(VoxelPosition other) => X == other.X && Y == other.Y && Z == other.Z;
            public override bool Equals(object? obj) => obj is VoxelPosition other && Equals(other);
            public override int GetHashCode() => (X << 16) | (Y << 8) | Z;
            public override string ToString() => $"({X}, {Y}, {Z})";
        }

        public class SmithingSession
        {
            private ICoreServerAPI sapi;
            private ModLogger modLogger;
            
            public BlockPos AnvilPos { get; set; }
            public int TotalVoxelsNeeded { get; set; }
            public int CurrentVoxels { get; set; }
            public int VoxelsToAdd { get; set; }
            public int VoxelsToRemove { get; set; }
            public int CurrentStage { get; set; }
            public ItemStack WorkItem { get; set; }
            public int RecipeId { get; set; }
            public int TotalHits { get; set; }
            public int LastHitTick { get; set; }
            public bool RecipeSelected { get; set; }
            public int AnvilRotationStep { get; set; }
            public int ItemRotation { get; set; }
            public string RecipeOutputName { get; set; }
            
            public int VoxelsUsedFromCurrentIngot { get; set; }
            public int TotalIngotsUsed { get; set; }
            public int RequiredIngots { get; set; }
            public bool NeedsMoreIngots { get; set; }
            public int VoxelsDeficit { get; set; }
            
            private HashSet<VoxelPosition> targetPositions = new HashSet<VoxelPosition>();
            private HashSet<VoxelPosition> currentPositions = new HashSet<VoxelPosition>();
            private Queue<VoxelPosition> addQueue = new Queue<VoxelPosition>();
            private Queue<VoxelPosition> removeQueue = new Queue<VoxelPosition>();
            private Dictionary<VoxelPosition, byte> targetValues = new Dictionary<VoxelPosition, byte>();
            
            public SmithingSession(ICoreServerAPI api, BlockPos pos, 
                                   ItemStack workItem, int recipeId, 
                                   byte[,,] voxels, bool recipeSelected,
                                   int anvilRotationStep, int itemRotation, 
                                   byte[] targetVoxels, ModLogger logger,
                                   int requiredIngots = 1)
            {
                sapi = api;
                AnvilPos = pos;
                WorkItem = workItem;
                RecipeId = recipeId;
                LastHitTick = 0;
                RecipeSelected = recipeSelected;
                AnvilRotationStep = anvilRotationStep;
                ItemRotation = itemRotation;
                modLogger = logger;
                RequiredIngots = requiredIngots;
                
                RecipeOutputName = $"рецепт #{RecipeId}";
                
                GetCurrentPositions(voxels);
                GetTargetPositionsFromAttribute(targetVoxels, anvilRotationStep, itemRotation);
                
                TotalVoxelsNeeded = targetPositions.Count;
                CurrentVoxels = currentPositions.Count;
                
                VoxelsUsedFromCurrentIngot = CurrentVoxels % VOXELS_PER_INGOT;
                TotalIngotsUsed = (int)Math.Ceiling((double)CurrentVoxels / VOXELS_PER_INGOT);
                
                if (TotalIngotsUsed > RequiredIngots)
                    RequiredIngots = TotalIngotsUsed;
                
                if (!RecipeSelected)
                {
                    CurrentStage = -1;
                    return;
                }
                
                DetermineOperations(voxels);
                CheckMaterialAvailability();
                
                modLogger.Log($"[AEAutoHelveHammer] Создана новая сессия для {RecipeOutputName}: " +
                            $"поворот предмета {itemRotation}°, вокселей: {CurrentVoxels}/{TotalVoxelsNeeded}, " +
                            $"слитков: {TotalIngotsUsed}/{RequiredIngots}");
            }
            
            private void GetCurrentPositions(byte[,,] voxels)
            {
                currentPositions.Clear();
                for (int x = 0; x < voxels.GetLength(0); x++)
                    for (int y = 0; y < voxels.GetLength(1); y++)
                        for (int z = 0; z < voxels.GetLength(2); z++)
                            if (voxels[x, y, z] != 0)
                                currentPositions.Add(new VoxelPosition(x, y, z));
            }
            
            private void GetTargetPositionsFromAttribute(byte[] targetVoxels, int anvilRotationStep, int itemRotation)
            {
                targetPositions.Clear();
                targetValues.Clear();
                
                for (int y = 0; y < 6; y++)
                {
                    for (int x = 0; x < 16; x++)
                    {
                        for (int z = 0; z < 16; z++)
                        {
                            int index = y * 256 + x * 16 + z;
                            if (index < targetVoxels.Length && targetVoxels[index] > 0)
                            {
                                int rotatedX = x;
                                int rotatedZ = z;
                                
                                int rotations = itemRotation / 90;
                                for (int r = 0; r < rotations; r++)
                                {
                                    int newX = rotatedZ;
                                    int newZ = 15 - rotatedX;
                                    rotatedX = newX;
                                    rotatedZ = newZ;
                                }
                                
                                int finalX = rotatedX;
                                int finalZ = rotatedZ;
                                
                                switch (anvilRotationStep)
                                {
                                    case 1:
                                        finalX = rotatedZ;
                                        finalZ = 15 - rotatedX;
                                        break;
                                    case 2:
                                        finalX = 15 - rotatedX;
                                        finalZ = 15 - rotatedZ;
                                        break;
                                    case 3:
                                        finalX = 15 - rotatedZ;
                                        finalZ = rotatedX;
                                        break;
                                }
                                
                                if (finalX >= 0 && finalX < 16 && finalZ >= 0 && finalZ < 16)
                                {
                                    VoxelPosition pos = new VoxelPosition(finalX, y, finalZ);
                                    targetPositions.Add(pos);
                                    targetValues[pos] = targetVoxels[index];
                                }
                            }
                        }
                    }
                }
            }
            
            private void DetermineOperations(byte[,,] currentVoxels)
            {
                addQueue.Clear();
                removeQueue.Clear();
                
                for (int y = 0; y < 6; y++)
                {
                    for (int x = 0; x < 16; x++)
                    {
                        for (int z = 0; z < 16; z++)
                        {
                            VoxelPosition pos = new VoxelPosition(x, y, z);
                            bool shouldExist = targetPositions.Contains(pos);
                            bool exists = currentVoxels[x, y, z] != 0;
                            
                            if (shouldExist && !exists)
                            {
                                addQueue.Enqueue(pos);
                            }
                            else if (!shouldExist && exists)
                            {
                                removeQueue.Enqueue(pos);
                            }
                        }
                    }
                }
                
                VoxelsToAdd = addQueue.Count;
                VoxelsToRemove = removeQueue.Count;
                
                if (VoxelsToRemove > 0)
                {
                    CurrentStage = 0;
                }
                else if (VoxelsToAdd > 0)
                {
                    CurrentStage = 1;
                }
                else
                {
                    CurrentStage = 2;
                }
            }
            
            private void CheckMaterialAvailability()
            {
                int maxVoxelsFromCurrentIngots = TotalIngotsUsed * VOXELS_PER_INGOT;
                
                if (CurrentVoxels >= maxVoxelsFromCurrentIngots && CurrentVoxels < TotalVoxelsNeeded)
                {
                    NeedsMoreIngots = true;
                    VoxelsDeficit = TotalVoxelsNeeded - CurrentVoxels;
                    
                    modLogger.Log($"[AEAutoHelveHammer] ⚠️ Для {RecipeOutputName} закончился материал! " +
                                $"Текущих: {CurrentVoxels}, Нужно всего: {TotalVoxelsNeeded}, " +
                                $"Не хватает {VoxelsDeficit} вокселей. Добавьте нагретый слиток!");
                }
                else
                {
                    NeedsMoreIngots = false;
                    VoxelsDeficit = 0;
                }
            }
            
            public bool UpdateAfterIngotAdded(byte[,,] newVoxels)
            {
                int newVoxelCount = 0;
                for (int x = 0; x < 16; x++)
                    for (int y = 0; y < 6; y++)
                        for (int z = 0; z < 16; z++)
                            if (newVoxels[x, y, z] != 0)
                                newVoxelCount++;
                
                if (newVoxelCount > CurrentVoxels)
                {
                    int added = newVoxelCount - CurrentVoxels;
                    CurrentVoxels = newVoxelCount;
                    TotalIngotsUsed = (int)Math.Ceiling((double)CurrentVoxels / VOXELS_PER_INGOT);
                    VoxelsUsedFromCurrentIngot = CurrentVoxels % VOXELS_PER_INGOT;
                    
                    modLogger.Log($"[AEAutoHelveHammer] ➕ Для {RecipeOutputName} добавлен новый слиток! " +
                                $"Получено {added} вокселей. Всего: {CurrentVoxels}, использовано слитков: {TotalIngotsUsed}");
                    
                    GetCurrentPositions(newVoxels);
                    DetermineOperations(newVoxels);
                    CheckMaterialAvailability();
                    
                    return true;
                }
                
                return false;
            }
            
            public void UpdateRotation(int newItemRotation, int newAnvilRotationStep, byte[] targetVoxels, byte[,,] currentVoxels)
            {
                ItemRotation = newItemRotation;
                AnvilRotationStep = newAnvilRotationStep;
                
                GetTargetPositionsFromAttribute(targetVoxels, AnvilRotationStep, ItemRotation);
                DetermineOperations(currentVoxels);
                
                modLogger.Log($"[AEAutoHelveHammer] 🔄 Поворот обновлен для {RecipeOutputName}: " +
                            $"теперь {ItemRotation}°, осталось добавить: {addQueue.Count}, удалить: {removeQueue.Count}");
            }
            
            public VoxelPosition? GetNextAddPosition() => addQueue.Count > 0 ? addQueue.Dequeue() : null;
            public VoxelPosition? GetNextRemovePosition() => removeQueue.Count > 0 ? removeQueue.Dequeue() : null;
            
            public bool ProcessNextHit(int currentTick)
            {
                if (!RecipeSelected) return false;
                if (currentTick - LastHitTick < 2) return false;
                
                LastHitTick = currentTick;
                TotalHits++;
                
                if (NeedsMoreIngots)
                {
                    if (TotalHits % 20 == 0)
                    {
                        modLogger.Log($"[AEAutoHelveHammer] ⏳ Ожидание добавления слитка для {RecipeOutputName}...");
                    }
                    return false;
                }
                
                if (CurrentStage == 0 && removeQueue.Count > 0)
                {
                    return true;
                }
                else if (CurrentStage == 0 && removeQueue.Count == 0 && addQueue.Count > 0)
                {
                    CurrentStage = 1;
                    return true;
                }
                else if (CurrentStage == 1 && addQueue.Count > 0)
                {
                    return true;
                }
                else if (CurrentStage == 1 && addQueue.Count == 0)
                {
                    CurrentStage = 2;
                    return false;
                }
                
                return false;
            }
            
            public bool IsComplete() => CurrentStage == 2;
            
            public int GetProgressPercent()
            {
                if (TotalVoxelsNeeded == 0) return 0;
                int remaining = addQueue.Count + removeQueue.Count;
                return ((TotalVoxelsNeeded - remaining) * 100) / TotalVoxelsNeeded;
            }
            
            public byte GetTargetValue(VoxelPosition pos)
            {
                return targetValues.TryGetValue(pos, out byte value) ? value : (byte)0;
            }
        }
        
        public AutoSmithingSystem(ICoreServerAPI api, object? registry, FieldInfo? recipes, 
                                  FieldInfo? voxelsField, FieldInfo? outputField, 
                                  FieldInfo? ingredientsField, ModLogger logger)
        {
            sapi = api;
            recipeRegistry = registry;
            recipesField = recipes;
            recipeVoxelsField = voxelsField;
            recipeOutputField = outputField;
            recipeIngredientsField = ingredientsField;
            modLogger = logger;
            
            var anvilType = Type.GetType("Vintagestory.GameContent.BlockEntityAnvil, VSSurvivalMod");
            if (anvilType != null)
            {
                anvilVoxelsField = anvilType.GetField("Voxels", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                anvilWorkItemStackField = anvilType.GetField("workItemStack", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                anvilSelectedRecipeIdField = anvilType.GetField("SelectedRecipeId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                anvilMeshAngleField = anvilType.GetField("MeshAngle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                anvilRotationField = anvilType.GetField("rotation", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                
                anvilCheckIfFinishedMethod = anvilType.GetMethod("CheckIfFinished", 
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                
                anvilCheckIfFinishedMethod ??= anvilType.GetMethod("CheckCrafting", 
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                anvilCheckIfFinishedMethod ??= anvilType.GetMethod("TryComplete", 
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                anvilCheckIfFinishedMethod ??= anvilType.GetMethod("TryCompleteCrafting", 
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                anvilCheckIfFinishedMethod ??= anvilType.GetMethod("OnCompleteCrafting", 
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                
                if (anvilCheckIfFinishedMethod != null)
                {
                    modLogger.Log($"[AEAutoHelveHammer] Найден метод завершения: {anvilCheckIfFinishedMethod.Name}");
                }
                
                if (anvilRotationField != null)
                {
                    modLogger.Log($"[AEAutoHelveHammer] Найдено поле rotation в наковальне");
                }
            }
            
            if (recipeVoxelsField != null)
            {
                modLogger.Log($"[AEAutoHelveHammer] Получено поле Voxels для работы с рецептами");
            }
            
            if (recipeIngredientsField != null)
            {
                modLogger.Log($"[AEAutoHelveHammer] Получено поле Ingredients для проверки рецептов");
            }

            // ДИАГНОСТИКА: Полная проверка реестра рецептов
            PerformFullDiagnostic();
        }

        // ДИАГНОСТИКА: Полная проверка всех рецептов по ID
        private void PerformFullDiagnostic()
        {
            try
            {
                var recipes = recipesField?.GetValue(recipeRegistry) as IList;
                if (recipes == null)
                {
                    modLogger.Log("recipes == null");
                    return;
                }
                
                modLogger.Log("=== ПОЛНАЯ ДИАГНОСТИКА ВСЕХ РЕЦЕПТОВ ПО ID ===");
                modLogger.Log($"Всего рецептов в реестре: {recipes.Count}");
                
                // Словарь для группировки по базовому типу
                var recipesByType = new Dictionary<string, List<(int id, string metal, string fullCode)>>();
                
                // Проходим по ВСЕМ ID от 0 до 289
                for (int i = 0; i < recipes.Count; i++)
                {
                    var recipe = recipes[i];
                    if (recipe == null) continue;
                    
                    var jsonOutput = recipeOutputField?.GetValue(recipe) as JsonItemStack;
                    if (jsonOutput?.ResolvedItemstack?.Collectible?.Code == null) continue;
                    
                    string outputCode = jsonOutput.ResolvedItemstack.Collectible.Code.ToString();
                    string outputPath = jsonOutput.ResolvedItemstack.Collectible.Code.Path;
                    
                    // Определяем базовый тип и металл
                    string baseType = "unknown";
                    string metal = "unknown";
                    
                    if (outputPath.Contains('-'))
                    {
                        int lastDash = outputPath.LastIndexOf('-');
                        baseType = outputPath.Substring(0, lastDash);
                        metal = outputPath.Substring(lastDash + 1);
                    }
                    
                    if (!recipesByType.ContainsKey(baseType))
                    {
                        recipesByType[baseType] = new List<(int id, string metal, string fullCode)>();
                    }
                    recipesByType[baseType].Add((i, metal, outputCode));
                }
                
                // Выводим ВСЕ рецепты по типам
                modLogger.Log("\n=== ВСЕ РЕЦЕПТЫ ПО ТИПАМ ===");
                foreach (var type in recipesByType.OrderBy(t => t.Key))
                {
                    modLogger.Log($"\n{type.Key}:");
                    foreach (var (id, metal, fullCode) in type.Value.OrderBy(x => x.id))
                    {
                        modLogger.Log($"  ID {id}: {metal} ({fullCode})");
                    }
                }
                
                // Выводим все ID подряд для удобства поиска
                modLogger.Log("\n=== ВСЕ ID ПОДРЯД ===");
                for (int i = 0; i < recipes.Count; i += 10)
                {
                    string line = $"ID {i:D3}-{Math.Min(i+9, recipes.Count-1):D3}: ";
                    for (int j = i; j < Math.Min(i+10, recipes.Count); j++)
                    {
                        var recipe = recipes[j];
                        if (recipe == null) continue;
                        
                        var jsonOutput = recipeOutputField?.GetValue(recipe) as JsonItemStack;
                        if (jsonOutput?.ResolvedItemstack?.Collectible?.Code != null)
                        {
                            string outputPath = jsonOutput.ResolvedItemstack.Collectible.Code.Path;
                            string shortName = outputPath.Length > 20 ? outputPath.Substring(0, 20) + "..." : outputPath;
                            line += $"[{j:D3}:{shortName}] ";
                        }
                    }
                    modLogger.Log(line);
                }
                
                // Специально ищем ID медной кирки
                modLogger.Log("\n=== ПОИСК МЕДНОЙ КИРКИ (pickaxehead-copper) ===");
                bool foundCopperPickaxe = false;
                for (int i = 0; i < recipes.Count; i++)
                {
                    var recipe = recipes[i];
                    if (recipe == null) continue;
                    
                    var jsonOutput = recipeOutputField?.GetValue(recipe) as JsonItemStack;
                    if (jsonOutput?.ResolvedItemstack?.Collectible?.Code == null) continue;
                    
                    string outputCode = jsonOutput.ResolvedItemstack.Collectible.Code.ToString();
                    if (outputCode.Contains("pickaxehead-copper"))
                    {
                        modLogger.Log($"✅ Найдена медная кирка: ID {i}");
                        foundCopperPickaxe = true;
                        
                        // Показываем полную информацию о рецепте
                        var ingredients = recipeIngredientsField?.GetValue(recipe) as CraftingRecipeIngredient[];
                        if (ingredients != null && ingredients.Length > 0)
                        {
                            var ing = ingredients[0];
                            string ingCode = ing.Code?.ToString() ?? "unknown";
                            string[] allowed = ing.AllowedVariants ?? new string[0];
                            modLogger.Log($"  Ингредиент: {ingCode}");
                            if (allowed.Length > 0)
                            {
                                modLogger.Log($"  AllowedVariants: [{string.Join(", ", allowed)}]");
                            }
                        }
                    }
                }
                
                if (!foundCopperPickaxe)
                {
                    modLogger.Log("❌ Медная кирка НЕ НАЙДЕНА в реестре!");
                    
                    // Показываем все кирки, чтобы понять сдвиг
                    modLogger.Log("\n=== ВСЕ КИРКИ В РЕЕСТРЕ ===");
                    for (int i = 0; i < recipes.Count; i++)
                    {
                        var recipe = recipes[i];
                        if (recipe == null) continue;
                        
                        var jsonOutput = recipeOutputField?.GetValue(recipe) as JsonItemStack;
                        if (jsonOutput?.ResolvedItemstack?.Collectible?.Code == null) continue;
                        
                        string outputCode = jsonOutput.ResolvedItemstack.Collectible.Code.ToString();
                        if (outputCode.Contains("pickaxehead-"))
                        {
                            modLogger.Log($"ID {i}: {outputCode}");
                        }
                    }
                }
                
                // Специально проверяем ID 100-150
                modLogger.Log("\n=== ДЕТАЛЬНЫЙ АНАЛИЗ ID 100-150 ===");
                for (int i = 100; i <= 150 && i < recipes.Count; i++)
                {
                    var recipe = recipes[i];
                    if (recipe == null) continue;
                    
                    var jsonOutput = recipeOutputField?.GetValue(recipe) as JsonItemStack;
                    if (jsonOutput?.ResolvedItemstack?.Collectible?.Code != null)
                    {
                        string outputCode = jsonOutput.ResolvedItemstack.Collectible.Code.ToString();
                        var ingredients = recipeIngredientsField?.GetValue(recipe) as CraftingRecipeIngredient[];
                        
                        modLogger.Log($"ID {i}: {outputCode}");
                        if (ingredients != null && ingredients.Length > 0)
                        {
                            var ing = ingredients[0];
                            string ingCode = ing.Code?.ToString() ?? "unknown";
                            string[] allowed = ing.AllowedVariants ?? new string[0];
                            modLogger.Log($"  Ингредиент: {ingCode}");
                            if (allowed.Length > 0)
                            {
                                modLogger.Log($"  AllowedVariants: [{string.Join(", ", allowed)}]");
                            }
                        }
                    }
                }
                
                // Статистика по типам
                modLogger.Log("\n=== СТАТИСТИКА ПО ТИПАМ ===");
                foreach (var type in recipesByType.OrderBy(t => t.Key))
                {
                    modLogger.Log($"  {type.Key}: {type.Value.Count} рецептов");
                }
                
                // Дубликаты
                modLogger.Log("\n=== ДУБЛИКАТЫ (одинаковые output) ===");
                var outputGroups = new Dictionary<string, List<int>>();
                for (int i = 0; i < recipes.Count; i++)
                {
                    var recipe = recipes[i];
                    if (recipe == null) continue;
                    
                    var jsonOutput = recipeOutputField?.GetValue(recipe) as JsonItemStack;
                    if (jsonOutput?.ResolvedItemstack?.Collectible?.Code == null) continue;
                    
                    string outputCode = jsonOutput.ResolvedItemstack.Collectible.Code.ToString();
                    
                    if (!outputGroups.ContainsKey(outputCode))
                    {
                        outputGroups[outputCode] = new List<int>();
                    }
                    outputGroups[outputCode].Add(i);
                }
                
                int duplicateCount = 0;
                foreach (var group in outputGroups.Where(g => g.Value.Count > 1).OrderBy(g => g.Key))
                {
                    duplicateCount++;
                    modLogger.Log($"  {group.Key}: ID {string.Join(", ", group.Value)} (всего {group.Value.Count})");
                }
                modLogger.Log($"Всего групп с дубликатами: {duplicateCount}");
                
                modLogger.Log("\n=== ДИАГНОСТИКА ЗАВЕРШЕНА ===");
            }
            catch (Exception ex)
            {
                modLogger.Log($"Ошибка диагностики: {ex.Message}");
            }
        }

        // Получаем металл из заготовки (только для отладки)
        private string GetMetalFromWorkItem(ItemStack workItem)
        {
            if (workItem?.Collectible?.Code == null) return "";
            
            string code = workItem.Collectible.Code.ToString();
            if (code.Contains("workitem-"))
            {
                return code.Replace("game:workitem-", "");
            }
            return "";
        }

        private bool DoesRecipeMatchIngredient(object recipe, ItemStack workItem)
        {
            if (recipe == null || workItem == null || recipeIngredientsField == null)
            {
                modLogger.LogToFileOnly($"RecipeMatch check failed: recipe null={recipe == null}, workItem null={workItem == null}, ingredientsField null={recipeIngredientsField == null}");
                return false;
            }
            
            try
            {
                var ingredientsValue = recipeIngredientsField.GetValue(recipe);
                
                if (ingredientsValue is CraftingRecipeIngredient[] ingredientsArray && ingredientsArray.Length > 0)
                {
                    var firstIngredient = ingredientsArray[0];
                    if (firstIngredient != null)
                    {
                        bool matches = firstIngredient.SatisfiesAsIngredient(workItem);
                        
                        if (!matches)
                        {
                            string recipeCode = "unknown";
                            if (recipeOutputField != null)
                            {
                                var jsonOutput = recipeOutputField.GetValue(recipe) as JsonItemStack;
                                recipeCode = jsonOutput?.ResolvedItemstack?.Collectible?.Code?.ToString() ?? "unknown";
                            }
                            
                            modLogger.Log($"[AEAutoHelveHammer] ⚠️ НЕСООТВЕТСТВИЕ! Предмет {workItem.Collectible.Code} не подходит для рецепта {recipeCode}");
                            
                            if (firstIngredient.Code != null)
                            {
                                modLogger.LogToFileOnly($"  Ингредиент ожидает: {firstIngredient.Type} {firstIngredient.Code}");
                                if (firstIngredient.AllowedVariants != null && firstIngredient.AllowedVariants.Length > 0)
                                {
                                    modLogger.LogToFileOnly($"  Разрешенные варианты: {string.Join(", ", firstIngredient.AllowedVariants)}");
                                }
                            }
                        }
                        
                        return matches;
                    }
                }
                
                modLogger.LogToFileOnly($"Ingredients field is not a CraftingRecipeIngredient array or is empty: {ingredientsValue?.GetType()}");
                return false;
            }
            catch (Exception ex)
            {
                modLogger.LogToFileOnly($"Error in DoesRecipeMatchIngredient: {ex.Message}");
                return false;
            }
        }
        
        private int GetRotationStepFromAngle(float angleRad)
        {
            float normalized = angleRad % (float)(Math.PI * 2);
            if (normalized < 0) normalized += (float)(Math.PI * 2);
            return (int)Math.Round(normalized / (float)(Math.PI / 2)) % 4;
        }

        private int GetItemRotation(object anvil, ItemStack workItem)
        {
            if (anvilRotationField != null)
            {
                try
                {
                    var rotationValue = anvilRotationField.GetValue(anvil);
                    if (rotationValue is int rot) return rot;
                }
                catch { }
            }
            
            if (workItem?.Attributes != null)
            {
                try
                {
                    return workItem.Attributes.GetInt("rotation", 0);
                }
                catch { }
            }
            
            return 0;
        }

        private int GetRequiredIngotsForRecipe(int recipeId)
        {
            if (recipesField == null || recipeRegistry == null) return 1;
            
            try
            {
                var recipes = recipesField.GetValue(recipeRegistry) as IList;
                if (recipes == null || recipeId < 0 || recipeId >= recipes.Count) return 1;
                
                var recipe = recipes[recipeId];
                if (recipe == null) return 1;
                
                var ingredientsProp = recipe.GetType().GetProperty("Ingredients");
                if (ingredientsProp != null)
                {
                    var ingredients = ingredientsProp.GetValue(recipe) as Array;
                    if (ingredients != null && ingredients.Length > 0) 
                    {
                        return ingredients.Length;
                    }
                }
                
                var ingredientProp = recipe.GetType().GetProperty("Ingredient");
                if (ingredientProp != null)
                {
                    var ingredient = ingredientProp.GetValue(recipe);
                    if (ingredient != null) return 1;
                }
                
                return 1;
            }
            catch (Exception ex)
            {
                modLogger.Log($"[AEAutoHelveHammer] Ошибка GetRequiredIngotsForRecipe: {ex.Message}");
                return 1;
            }
        }

        private bool CheckForNewIngot(BlockPos anvilPos, object anvil, SmithingSession session, byte[,,] currentVoxels)
        {
            try
            {
                ItemStack? workItem = anvilWorkItemStackField?.GetValue(anvil) as ItemStack;
                if (workItem == null) return false;
                
                int newVoxelCount = 0;
                for (int x = 0; x < 16; x++)
                    for (int y = 0; y < 6; y++)
                        for (int z = 0; z < 16; z++)
                            if (currentVoxels[x, y, z] != 0)
                                newVoxelCount++;
                
                if (newVoxelCount > session.CurrentVoxels)
                {
                    return session.UpdateAfterIngotAdded(currentVoxels);
                }
                
                return false;
            }
            catch (Exception ex)
            {
                modLogger.Log($"[AEAutoHelveHammer] Ошибка CheckForNewIngot: {ex.Message}");
                return false;
            }
        }

        private byte[]? GetTargetVoxelsFromRecipe(int recipeId)
        {
            if (recipeVoxelCache.TryGetValue(recipeId, out byte[]? cached))
                return cached;

            if (recipesField == null || recipeRegistry == null || recipeVoxelsField == null)
                return null;
            
            try
            {
                var recipes = recipesField.GetValue(recipeRegistry) as IList;
                if (recipes == null || recipeId < 0 || recipeId >= recipes.Count)
                    return null;
                
                var recipe = recipes[recipeId];
                if (recipe == null) return null;
                
                bool[,,]? recipeVoxels = recipeVoxelsField.GetValue(recipe) as bool[,,];
                if (recipeVoxels == null) return null;
                
                byte[] result = new byte[VOXEL_TOTAL];
                
                for (int x = 0; x < 16; x++)
                {
                    for (int y = 0; y < 6; y++)
                    {
                        for (int z = 0; z < 16; z++)
                        {
                            if (x < recipeVoxels.GetLength(0) && 
                                y < recipeVoxels.GetLength(1) && 
                                z < recipeVoxels.GetLength(2) && 
                                recipeVoxels[x, y, z])
                            {
                                int index = y * 256 + x * 16 + z;
                                result[index] = 1;
                            }
                        }
                    }
                }
                
                recipeVoxelCache[recipeId] = result;
                modLogger.LogToFileOnly($"Loaded target voxels for recipe #{recipeId}: {CountVoxels(result)} voxels");
                return result;
            }
            catch (Exception ex)
            {
                modLogger.LogToFileOnly($"Error getting target voxels for recipe #{recipeId}: {ex.Message}");
                return null;
            }
        }

        private int CountVoxels(byte[] voxels)
        {
            int count = 0;
            for (int i = 0; i < voxels.Length; i++)
                if (voxels[i] > 0) count++;
            return count;
        }

        private byte[,,] DecompressVoxels(byte[] compressedData)
        {
            byte[,,] result = new byte[16, 6, 16];
            
            if (compressedData == null) return result;
            
            if (compressedData.Length == VOXEL_TOTAL)
            {
                int index = 0;
                for (int y = 0; y < 6; y++)
                    for (int x = 0; x < 16; x++)
                        for (int z = 0; z < 16; z++)
                            if (index < compressedData.Length)
                                result[x, y, z] = compressedData[index++];
                return result;
            }
            
            if (compressedData.Length != COMPRESSED_SIZE) return result;
            
            int dataIndex = 0;
            int voxelIndex = 0;
            int totalVoxels = 16 * 6 * 16;
            
            while (dataIndex + 1 < compressedData.Length && voxelIndex < totalVoxels)
            {
                byte count = compressedData[dataIndex++];
                byte value = compressedData[dataIndex++];
                
                for (int i = 0; i < count && voxelIndex < totalVoxels; i++)
                {
                    int x = voxelIndex % 16;
                    int y = (voxelIndex / 16) % 6;
                    int z = voxelIndex / (16 * 6);
                    
                    result[x, y, z] = value;
                    voxelIndex++;
                }
            }
            
            return result;
        }

        private byte[] CompressVoxels(byte[,,] voxels)
        {
            List<byte> compressed = new List<byte>();
            
            List<byte> flatList = new List<byte>();
            for (int y = 0; y < 6; y++)
                for (int x = 0; x < 16; x++)
                    for (int z = 0; z < 16; z++)
                        flatList.Add(voxels[x, y, z]);
            
            int index = 0;
            while (index < flatList.Count)
            {
                byte currentValue = flatList[index];
                byte count = 1;
                
                while (index + count < flatList.Count && 
                       flatList[index + count] == currentValue && 
                       count < 255)
                {
                    count++;
                }
                
                compressed.Add(count);
                compressed.Add(currentValue);
                index += count;
            }
            
            while (compressed.Count < COMPRESSED_SIZE)
                compressed.Add(0);
            
            return compressed.Take(COMPRESSED_SIZE).ToArray();
        }

        private byte[,,]? GetVoxelsFromItemStack(ItemStack itemStack)
        {
            if (itemStack?.Attributes == null || !itemStack.Attributes.HasAttribute("voxels"))
                return null;
            
            byte[]? voxelData = itemStack.Attributes.GetBytes("voxels");
            return voxelData == null ? null : DecompressVoxels(voxelData);
        }

        private void SetVoxelsToItemStack(ItemStack itemStack, byte[,,] voxels)
        {
            if (itemStack?.Attributes == null) return;
            byte[] compressed = CompressVoxels(voxels);
            itemStack.Attributes.SetBytes("voxels", compressed);
        }

        private void SyncVoxels(object anvil, byte[,,] voxels)
        {
            try
            {
                anvilVoxelsField?.SetValue(anvil, voxels);
                
                ItemStack? workItem = anvilWorkItemStackField?.GetValue(anvil) as ItemStack;
                if (workItem != null)
                {
                    SetVoxelsToItemStack(workItem, voxels);
                    workItem.Attributes?.SetInt("meshRefId", 0);
                }
                
                MarkAnvilDirty(anvil);
                ForceRedraw(anvil);
                TriggerClientUpdate(anvil);
            }
            catch (Exception ex)
            {
                modLogger.Log($"[AEAutoHelveHammer] Ошибка синхронизации: {ex.Message}");
            }
        }

        private void MarkAnvilDirty(object anvil)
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
                    sapi.World.BlockAccessor.MarkBlockDirty(pos);
                    sapi.World.BlockAccessor.MarkBlockModified(pos);
                }
            }
            catch (Exception ex)
            {
                modLogger.Log($"[AEAutoHelveHammer] Ошибка MarkAnvilDirty: {ex.Message}");
            }
        }

        private void ForceRedraw(object anvil)
        {
            try
            {
                BlockPos? pos = anvil.GetType().GetProperty("Pos")?.GetValue(anvil) as BlockPos;
                if (pos == null) return;
                
                sapi.World.BlockAccessor.MarkBlockDirty(pos);
                sapi.World.BlockAccessor.MarkBlockModified(pos);
                
                var capiField = anvil.GetType().GetField("capi", BindingFlags.NonPublic | BindingFlags.Instance);
                if (capiField != null)
                {
                    var capi = capiField.GetValue(anvil);
                    if (capi != null)
                    {
                        var reloadMethod = capi.GetType().GetMethod("ReloadBlockEntityShape", new Type[] { typeof(BlockPos) });
                        if (reloadMethod != null)
                        {
                            reloadMethod.Invoke(capi, new object[] { pos! });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                modLogger.Log($"[AEAutoHelveHammer] Ошибка ForceRedraw: {ex.Message}");
            }
        }

        private void TriggerClientUpdate(object anvil)
        {
            try
            {
                var updateMethod = anvil.GetType().GetMethod("Update", Type.EmptyTypes);
                if (updateMethod != null)
                {
                    updateMethod.Invoke(anvil, null);
                }
                
                BlockPos? pos = anvil.GetType().GetProperty("Pos")?.GetValue(anvil) as BlockPos;
                if (pos != null)
                {
                    sapi.World.BlockAccessor.MarkBlockDirty(pos);
                }
            }
            catch (Exception ex)
            {
                modLogger.Log($"[AEAutoHelveHammer] Ошибка TriggerClientUpdate: {ex.Message}");
            }
        }

        private void CompleteCrafting(BlockPos anvilPos, object anvil, int recipeId)
        {
            try
            {
                modLogger.Log($"[AEAutoHelveHammer] ✅ Завершена ковка: рецепт #{recipeId} в {anvilPos}");
                
                justCompleted[anvilPos] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                
                if (anvilCheckIfFinishedMethod == null) return;

                anvilCheckIfFinishedMethod.Invoke(anvil, new object?[] { null });
                MarkAnvilDirty(anvil);
                ForceRedraw(anvil);
            }
            catch (Exception ex)
            {
                modLogger.Log($"[AEAutoHelveHammer] Ошибка CompleteCrafting: {ex.Message}");
            }
        }

        public bool HasActiveSession(BlockPos pos)
        {
            return activeSessions.ContainsKey(pos);
        }

        public void CreateSession(BlockPos anvilPos, object anvil, int recipeId, ItemStack workItem)
        {
            try
            {
                if (workItem?.Collectible == null) return;
                
                var recipes = recipesField?.GetValue(recipeRegistry) as IList;
                if (recipes == null || recipeId < 0 || recipeId >= recipes.Count)
                {
                    modLogger.Log($"[AEAutoHelveHammer] Ошибка: рецепт #{recipeId} не найден в реестре!");
                    PerformFullDiagnostic();
                    return;
                }
                
                var recipe = recipes[recipeId];
                if (recipe == null)
                {
                    modLogger.Log($"[AEAutoHelveHammer] Ошибка: рецепт #{recipeId} равен null!");
                    return;
                }
                
                // Диагностика: показываем информацию о рецепте
                var jsonOutput = recipeOutputField?.GetValue(recipe) as JsonItemStack;
                string outputCode = jsonOutput?.ResolvedItemstack?.Collectible?.Code?.ToString() ?? "unknown";
                modLogger.Log($"[CreateSession] ID {recipeId}: {outputCode}");
                
                // Проверяем совместимость
                if (!DoesRecipeMatchIngredient(recipe, workItem))
                {
                    string metal = GetMetalFromWorkItem(workItem);
                    modLogger.Log($"[AEAutoHelveHammer] ⚠️ НЕСОВМЕСТИМОСТЬ! Предмет {workItem.Collectible.Code} (металл: {metal}) не подходит для рецепта #{recipeId}.");
                    
                    modLogger.Log($"[AEAutoHelveHammer] ⛔ Сессия не создана. Молот остановлен.");
                    
                    return;
                }
                
                // Если совместимость есть - продолжаем как обычно
                byte[,,]? voxels = anvilVoxelsField?.GetValue(anvil) as byte[,,];
                if (voxels == null) return;
                
                int rotationStep = 0;
                if (anvilMeshAngleField != null)
                {
                    var angleValue = anvilMeshAngleField.GetValue(anvil);
                    if (angleValue is float angleRad)
                        rotationStep = GetRotationStepFromAngle(angleRad);
                }
                
                int itemRotation = GetItemRotation(anvil, workItem);
                byte[]? targetVoxels = GetTargetVoxelsFromRecipe(recipeId);
                if (targetVoxels == null) return;
                
                int requiredIngots = GetRequiredIngotsForRecipe(recipeId);
                
                modLogger.Log($"[AEAutoHelveHammer] 🔨 Создание сессии для ковки: рецепт #{recipeId} в {anvilPos}");
                
                var newSession = new SmithingSession(sapi, anvilPos, 
                                                    workItem, recipeId, 
                                                    voxels, true, 
                                                    rotationStep, itemRotation, 
                                                    targetVoxels, modLogger,
                                                    requiredIngots);
                activeSessions[anvilPos] = newSession;
            }
            catch (Exception ex)
            {
                modLogger.Log($"[AEAutoHelveHammer] Ошибка CreateSession: {ex.Message}");
            }
        }

        public void OnHammerHit(BlockPos anvilPos, object anvil, int currentTick, float speed, 
                                Dictionary<BlockPos, float> lastAccumHits, Dictionary<BlockPos, int> lastHitTicks)
        {
            if (anvil == null) return;
            
            if (justCompleted.TryGetValue(anvilPos, out long completionTime))
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                
                ItemStack? currentWorkItem = anvilWorkItemStackField?.GetValue(anvil) as ItemStack;
                if (currentWorkItem == null)
                {
                    justCompleted.Remove(anvilPos);
                    if (activeSessions.ContainsKey(anvilPos))
                        activeSessions.Remove(anvilPos);
                    modLogger.Log($"[AEAutoHelveHammer] Предмет убран с наковальни в {anvilPos}, ожидание завершено");
                }
                else if (now - completionTime > COMPLETION_COOLDOWN_MS)
                {
                    justCompleted.Remove(anvilPos);
                    if (activeSessions.ContainsKey(anvilPos))
                        activeSessions.Remove(anvilPos);
                }
                
                return;
            }
            
            try
            {
                ItemStack? workItem = anvilWorkItemStackField?.GetValue(anvil) as ItemStack;
                if (workItem?.Collectible == null) return;
                
                byte[,,]? voxels = anvilVoxelsField?.GetValue(anvil) as byte[,,];
                if (voxels == null) return;
                
                int currentRecipeId = -1;
                bool recipeSelected = false;
                int rotationStep = 0;
                
                if (anvilSelectedRecipeIdField != null)
                {
                    var value = anvilSelectedRecipeIdField.GetValue(anvil);
                    if (value != null)
                    {
                        currentRecipeId = (int)value;
                        recipeSelected = currentRecipeId >= 0;
                    }
                }
                
                int itemRotation = GetItemRotation(anvil, workItem);
                
                if (anvilMeshAngleField != null)
                {
                    var angleValue = anvilMeshAngleField.GetValue(anvil);
                    if (angleValue is float angleRad)
                        rotationStep = GetRotationStepFromAngle(angleRad);
                }
                
                if (!recipeSelected)
                {
                    if (activeSessions.ContainsKey(anvilPos))
                    {
                        string lastRecipeName = activeSessions[anvilPos].RecipeOutputName;
                        modLogger.Log($"[AEAutoHelveHammer] ⏹️ Отмена ковки {lastRecipeName} в {anvilPos}");
                        activeSessions.Remove(anvilPos);
                    }
                    return;
                }
                
                byte[]? targetVoxels = GetTargetVoxelsFromRecipe(currentRecipeId);
                if (targetVoxels == null) return;
                
                byte[,,]? itemVoxels = GetVoxelsFromItemStack(workItem);
                if (itemVoxels != null)
                {
                    bool match = true;
                    for (int x = 0; x < 16 && match; x++)
                        for (int y = 0; y < 6 && match; y++)
                            for (int z = 0; z < 16 && match; z++)
                                if (voxels[x, y, z] != itemVoxels[x, y, z])
                                    match = false;
                    
                    if (!match)
                        SetVoxelsToItemStack(workItem, voxels);
                }
                else
                {
                    SetVoxelsToItemStack(workItem, voxels);
                }
                
                if (!activeSessions.ContainsKey(anvilPos))
                {
                    int requiredIngots = GetRequiredIngotsForRecipe(currentRecipeId);
                    
                    var recipes = recipesField?.GetValue(recipeRegistry) as IList;
                    if (recipes != null && currentRecipeId >= 0 && currentRecipeId < recipes.Count)
                    {
                        var recipe = recipes[currentRecipeId];
                        if (recipe != null && !DoesRecipeMatchIngredient(recipe, workItem))
                        {
                            modLogger.Log($"[AEAutoHelveHammer] ⛔ Попытка ковки несовместимого рецепта! Игнорируем удар.");
                            return;
                        }
                    }
                    
                    modLogger.Log($"[AEAutoHelveHammer] 🔨 Начало новой сессии ковки (по удару): рецепт #{currentRecipeId} в {anvilPos}");
                    
                    var newSession = new SmithingSession(sapi, anvilPos, 
                                                        workItem, currentRecipeId, 
                                                        voxels, recipeSelected, 
                                                        rotationStep, itemRotation, 
                                                        targetVoxels, modLogger,
                                                        requiredIngots);
                    activeSessions[anvilPos] = newSession;
                }
                else
                {
                    var session = activeSessions[anvilPos];
                    
                    bool newIngotAdded = CheckForNewIngot(anvilPos, anvil, session, voxels);
                    
                    if (newIngotAdded)
                    {
                        var updatedSession = new SmithingSession(sapi, anvilPos, 
                            workItem, currentRecipeId, voxels, recipeSelected, 
                            rotationStep, itemRotation, targetVoxels, modLogger,
                            session.RequiredIngots);
                        activeSessions[anvilPos] = updatedSession;
                        session = updatedSession;
                    }
                    else if (session.ItemRotation != itemRotation)
                    {
                        modLogger.Log($"[AEAutoHelveHammer] 🔄 Поворот предмета для рецепта #{currentRecipeId} изменен: {session.ItemRotation}° -> {itemRotation}°");
                        
                        session.UpdateRotation(itemRotation, rotationStep, targetVoxels, voxels);
                    }
                    else if (session.AnvilRotationStep != rotationStep || session.RecipeId != currentRecipeId)
                    {
                        modLogger.Log($"[AEAutoHelveHammer] 🔄 Изменение рецепта/поворота наковальни для рецепта #{currentRecipeId}");
                        
                        var newSession = new SmithingSession(sapi, anvilPos, 
                                                            workItem, currentRecipeId, 
                                                            voxels, recipeSelected, 
                                                            rotationStep, itemRotation, 
                                                            targetVoxels, modLogger,
                                                            session.RequiredIngots);
                        activeSessions[anvilPos] = newSession;
                        session = newSession;
                    }
                    
                    if (activeSessions.TryGetValue(anvilPos, out var smithingSession))
                    {
                        if (smithingSession.ProcessNextHit(currentTick))
                        {
                            bool changesApplied = ApplyVoxelChanges(anvil, smithingSession, voxels, targetVoxels);
                            if (changesApplied)
                            {
                                int progress = smithingSession.GetProgressPercent();
                                if (smithingSession.TotalHits % 5 == 0 || progress % 25 == 0)
                                {
                                    modLogger.Log($"[AEAutoHelveHammer] Рецепт #{currentRecipeId}: прогресс {progress}% (ударов: {smithingSession.TotalHits})");
                                }
                            }
                        }
                        
                        if (smithingSession.IsComplete())
                        {
                            CompleteCrafting(anvilPos, anvil, currentRecipeId);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                modLogger.Log($"[AEAutoHelveHammer] Ошибка: {ex.Message}");
                modLogger.LogToFileOnly($"Stack trace: {ex.StackTrace}");
            }
        }
        
        private bool ApplyVoxelChanges(object anvil, SmithingSession session, byte[,,] voxels, byte[] targetVoxels)
        {
            try
            {
                if (voxels == null) return false;
                bool changed = false;
                
                int currentVoxelCount = 0;
                for (int x = 0; x < 16; x++)
                    for (int y = 0; y < 6; y++)
                        for (int z = 0; z < 16; z++)
                            if (voxels[x, y, z] != 0)
                                currentVoxelCount++;
                
                if (session.CurrentStage == 0)
                {
                    var pos = session.GetNextRemovePosition();
                    if (pos.HasValue)
                    {
                        int x = pos.Value.X, y = pos.Value.Y, z = pos.Value.Z;
                        if (x >= 0 && x < voxels.GetLength(0) && y >= 0 && y < voxels.GetLength(1) && z >= 0 && z < voxels.GetLength(2))
                        {
                            if (voxels[x, y, z] != 0)
                            {
                                voxels[x, y, z] = 0;
                                changed = true;
                                modLogger.Log($"[AEAutoHelveHammer] ➖ Рецепт #{session.RecipeId}: удален лишний воксель из {pos.Value}");
                            }
                        }
                    }
                }
                else if (session.CurrentStage == 1)
                {
                    int maxVoxelsFromCurrentIngots = session.TotalIngotsUsed * VOXELS_PER_INGOT;
                    
                    if (currentVoxelCount >= maxVoxelsFromCurrentIngots)
                    {
                        session.NeedsMoreIngots = true;
                        session.VoxelsDeficit = session.TotalVoxelsNeeded - currentVoxelCount;
                        
                        if (session.TotalHits % 20 == 0)
                        {
                            modLogger.Log($"[AEAutoHelveHammer] ⚠️ Рецепт #{session.RecipeId}: закончился материал! " +
                                        $"Добавьте нагретый слиток (не хватает {session.VoxelsDeficit} вокселей)");
                        }
                        
                        return false;
                    }
                    
                    var pos = session.GetNextAddPosition();
                    if (pos.HasValue)
                    {
                        int x = pos.Value.X, y = pos.Value.Y, z = pos.Value.Z;
                        if (x >= 0 && x < voxels.GetLength(0) && y >= 0 && y < voxels.GetLength(1) && z >= 0 && z < voxels.GetLength(2))
                        {
                            if (voxels[x, y, z] == 0)
                            {
                                byte targetValue = session.GetTargetValue(pos.Value);
                                if (targetValue > 0)
                                {
                                    voxels[x, y, z] = targetValue;
                                    changed = true;
                                    session.VoxelsUsedFromCurrentIngot++;
                                }
                            }
                        }
                    }
                }
                
                if (changed)
                {
                    SyncVoxels(anvil, voxels);
                    
                    int newVoxelCount = 0;
                    for (int x = 0; x < 16; x++)
                        for (int y = 0; y < 6; y++)
                            for (int z = 0; z < 16; z++)
                                if (voxels[x, y, z] != 0)
                                    newVoxelCount++;
                    
                    session.CurrentVoxels = newVoxelCount;
                }
                
                return changed;
            }
            catch (Exception ex)
            {
                modLogger.Log($"[AEAutoHelveHammer] Ошибка ApplyVoxelChanges: {ex.Message}");
                return false;
            }
        }
        
        public void Dispose() 
        { 
            activeSessions.Clear();
            recipeVoxelCache.Clear();
        }
    }
}
