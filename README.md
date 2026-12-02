## <span style="color:skyblue">断箭工具包

此断箭工具包，目前包含五款软件：

<span style="color:skyblue">**断箭数据库编辑器**</span> --依赖包安装处

<span style="color:skyblue">**断箭客户端**

<span style="color:skyblue">**断箭服务端**

<span style="color:skyblue">**断箭模型提取器**

<span style="color:skyblue">**断箭资产管理器**

源码与依赖库通过以下代码安装：
```powershell
git clone https://github.com/XueLingBaiLu/BA_Tools.git
cd BA_Tools\断箭数据库编辑器
uv sync --all-extras
```

<<<<<<< HEAD
## <span style="color:skyblue">服务端与客户端

服务端与客户端开放的端口为：

(TCP+UDP) 30298

(TCP+UDP) 30299

(TCP+UDP) 5001

在启动服务端与客户端的情况下，<span style="color:red">建议将反作弊关闭再启动，不然可能有封号风险。

服务端与客户端会修改游戏的global-metadata.dat 文件，以将API 接入本地，因此<span style="color:green">建议在游玩过后通过验证游戏的完整性还原游戏</span>。目前只测试过遭遇战可以正常运行，场景没有测试。

作者本人目前使用的是Steam上的<span style="color:white">Porthole</span>软件进行自建服务端联机，通过<span style="color:white">Porthole</span>开放端口后，启动服务端与客户端，会要你输入IP地址，直接回车即可。待服务端与客户端都启动完毕过后，再启动游戏，多人游戏中，即可创建遭遇战房间。

## <span style="color:skyblue">数据库编辑器（数据侧工具）

该数据库编辑器可以加载、编辑、保存data.unity3d的数据库文件，不过也可以导出为BA_Mod.zip的压缩包形式数据库文件。

数据库编辑器左上角的☰下，📂文件，外部数据库补丁... 可以给游戏的GameAssembly.dll 文件打上外部数据库补丁，打完补丁后，在游戏根目录创建BA_Mod文件夹，将BA_Mod.zip这个压缩包形式的数据库文件放进去，游戏即可加载该数据库。

同样的，打完外部数据库补丁后，也<span style="color:green">推荐用还原游戏完整性</span>，将GameAssembly.dll还原，但BA_Mod文件夹以及里面的BA_Mod.zip不会被删除，也不会被加载，若有需要，需手动删除。

## <span style="color:skyblue">模型提取器

可以提取断箭的模型文件为.blend工程文件。

## <span style="color:skyblue">资产管理器

可以将.bundle资产文件登记进断箭的catalog，使游戏可以加载该.bundle文件。

可以通过Unity 将.blend工程文件烘焙为.bundle文件，似乎还可以将.png文件烘焙为.bundle文件，但我没有专门测试过。
=======
服务端开放的端口为：
30298
30299
5001
>>>>>>> 36ceac8ee1c8e83cae4fe6d8e1f0cc0085800ffa
