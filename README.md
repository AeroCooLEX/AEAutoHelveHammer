Версия игры: v1.22.0-rc.2 (нестабильная) 
C# Framework: .NET 10.0.4 
Версия Zstd: 1.5.5 
Операционная система: Linux (Linux Mint 22.1) [Ядро 6.8.0.101]
The helve hammer can now forge more than just plates and ingots. 
Mod support: To make the hammer support (or not support) custom items, it is enough to add attributes/helvehammerworkable: true or false to the output item. 
By default, if such an attribute does not exist, it means true (DefaultWorkable).
Config:
AllWorkable - will this work for any items (default - false)
DefaultWorkable - default attribute (default - true)
AnvilTier - minimum anvil tier (default - 3, iron)
