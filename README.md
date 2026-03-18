# WxAppUnpacker

**微信小程�?wxapkg 文件解密与反编译工具**

[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20macOS-lightgrey)](https://github.com/yourusername/WxAppUnpacker)

---

## 📖 项目简�?
WxAppUnpacker 是一个用�?C# 开发的微信小程序反编译工具，无需任何外部依赖（Node.js、npm 等），即可完整解密和解包 wxapkg 文件，并反编译出 WXML、JSON 等源代码�?
### �?主要特�?
- 🔐 **完整解密** - 支持 V1MMWX 格式�?AES-256-CBC 加密
- 📦 **完整解包** - 提取所有文件（WXML、WXSS、JS、JSON、图片等�?- 🔍 **WXML 反编�?* - 从编译后�?JS 函数恢复原始 WXML 结构
- 📋 **JSON 生成** - 自动生成 app.json 和页面配置文�?- 🚀 **零依�?* - 仅需 .NET SDK，无需 Node.js �?npm
- 🎯 **跨平�?* - 支持 Windows、Linux、macOS

---

## 🚀 快速开�?
### 系统要求

- **.NET 10.0 SDK** 或更高版�?
### 安装步骤

1. **克隆项目**
```bash
git clone https://github.com/yourusername/WxAppUnpacker.git
cd WxAppUnpacker
```

2. **构建项目**
```bash
dotnet build -c Release
```

3. **运行工具**
```bash
dotnet run -- auto <输入文件.wxapkg> -o <输出目录> --wxid <小程�?ID>
```

---

## 📖 使用说明

### 命令 1：auto（推荐）

自动检测加密状态，解密并解包文件�?
```bash
dotnet run -- auto __APP__.wxapkg -o ./output --wxid wxXXXXXXXXXXXXXXXX
```

**参数说明�?*
- `<input>` - 输入�?wxapkg 文件路径（必需�?- `-o, --output` - 输出目录（可选）
- `--wxid` - 小程�?ID（可选，自动从路径提取）
- `-k, --keep` - 保留中间文件（可选）
- `-v, --verbose` - 显示详细信息（可选）

### 命令 2：decrypt

仅解密加密的 wxapkg 文件�?
```bash
dotnet run -- decrypt __APP__.wxapkg decrypted.wxapkg --wxid wxXXXXXXXXXXXXXXXX
```

### 命令 3：unpack

仅解包已解密�?wxapkg 文件�?
```bash
dotnet run -- unpack decrypted.wxapkg -o ./output
```

---

## 💡 使用示例

### 示例 1：从微信缓存提取小程�?
```bash
# 文件位置（Windows）：
# C:\Users\用户名\Documents\WeChat Files\Applet\wxXXXXXXXXXXXXXXXX\__APP__.wxapkg

# 一键解密解�?dotnet run -- auto "C:\Users\用户名\Documents\WeChat Files\Applet\wxXXXXXXXXXXXXXXXX\__APP__.wxapkg" -o ./myapp
```

wxid 会自动从路径提取，无需手动指定�?
### 示例 2：指�?wxid

```bash
dotnet run -- auto app.wxapkg -o ./output --wxid wxXXXXXXXXXXXXXXXX
```

### 示例 3：查看详细过�?
```bash
dotnet run -- auto app.wxapkg -o ./output --wxid wxXXXXXXXXXXXXXXXX -v
```

---

## 📂 输出结构

```
output/
├── app.json              # 小程序配置（自动生成）✅
├── app.js                # 入口文件（占位符）✅
├── pages/                # 页面目录
�?  ├── home/
�?  �?  ├── index.wxml    # 页面结构（反编译）✅
�?  �?  ├── index.wxss    # 样式文件（占位符）⚠�?�?  �?  └── index.json    # 页面配置（自动生成）�?�?  └── ...
├── components/           # 组件目录 �?└── static/              # 静态资源（图片等）�?```

---

## 🔍 工作原理

### 解密流程

1. **检测文件头** - V1MMWX 表示已加密，0xBE 表示未加�?2. **提取 wxid** - 从文件路径或用户指定
3. **生成密钥** - PBKDF2(wxid, "saltiest", 1000 次迭�?
4. **AES 解密** - AES-256-CBC 模式
5. **XOR 解密** - 使用 wxid 字符进行 XOR

### WXML 反编译流�?
1. **提取 x 数组** - 获取所有页面路�?2. **查找函数定义** - e_[x[N]]={f:mN,...}
3. **提取函数�?* - 括号计数�?4. **解析语句** - _n(), _v(), _mz(), _rz(), _()
5. **构建元素�?* - �?return 语句找根节点
6. **生成 WXML** - 递归转换�?XML 格式

---

## 📊 支持情况

| 文件类型 | 支持状�?| 说明 |
|---------|---------|------|
| WXML | �?完整支持 | �?JS 函数反编�?|
| WXSS | ⚠️ 部分支持 | 生成占位符文�?|
| JS | ⚠️ 部分支持 | app.js 占位�?|
| JSON | �?完整支持 | 自动生成配置 |
| 图片 | �?完整支持 | 原样提取 |

---

## ⚠️ 注意事项

1. **wxid 获取**
   - 通常可以从文件路径自动提�?   - 格式：`Applet\<wxid>\__APP__.wxapkg`

2. **文件头检�?*
   - `V1MMWX` = 已加�?   - `0xBE` = 未加�?
3. **法律风险**
   - ⚠️ 仅供学习和研究使�?   - ⚠️ 请勿用于侵犯他人知识产权
   - ⚠️ 使用本工具产生的后果由使用者自行承�?
---

## 🛠�?开发指�?
### 构建项目

```bash
dotnet build
```

### 发布单文�?
```bash
# Windows
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true

# Linux
dotnet publish -c Release -r linux-x64 --self-contained false -p:PublishSingleFile=true

# macOS
dotnet publish -c Release -r osx-x64 --self-contained false -p:PublishSingleFile=true
```

---

## 📄 许可�?
MIT License - 详见 [LICENSE](LICENSE) 文件

---

## 🙏 致谢

- 感谢 [wxappUnpacker](https://github.com/xuedingmiaojun/wxappUnpacker) 项目的启�?- 感谢 .NET 社区的强大工具链

---

## 📬 反馈与支�?
如有问题或建议，请提�?[Issue](https://github.com/yourusername/WxAppUnpacker/issues) �?[Pull Request](https://github.com/yourusername/WxAppUnpacker/pulls)�?
---

**最后更�?*: 2024-03-18  
**版本**: v2.0  
**状�?*: �?核心功能完成
