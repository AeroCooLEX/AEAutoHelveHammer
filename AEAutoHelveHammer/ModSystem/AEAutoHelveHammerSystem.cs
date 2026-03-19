using Vintagestory.API.Common;
using Vintagestory.API.Server;
using AEAutoHelveHammer.Automation;

namespace AEAutoHelveHammer
{
    public class AEAutoHelveHammerSystem : ModSystem
    {
        private ModConfig config = null!;

        public override void StartPre(ICoreAPI api)
        {
            base.StartPre(api);
            config = ModConfig.Load(api);
            api.Logger.Notification("[AEAutoHelveHammer] Configuration loaded. EnableMod: {0}, AllWorkable: {1}, DefaultWorkable: {2}", 
                config.EnableMod, config.AllWorkable, config.DefaultWorkable);
        }

        public override void StartServerSide(ICoreServerAPI api)
        {
            base.StartServerSide(api);
            
            api.Logger.Notification("[AEAutoHelveHammer] Starting server-side initialization...");
            
            // Передаём конфиг в статический класс
            AutoHelveHammer.InitializeConfig(config);
            AutoHelveHammer.RegisterHelveHammerListener(api);
        }
        
        public override void Dispose()
        {
            base.Dispose();
        }
    }
}
