using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace WxAppUnpacker.Core
{
    /// <summary>
    /// wxapkg 文件结构定义
    /// </summary>
    public class WxapkgFileEntry
    {
        public string Name { get; set; } = "";
        public int Offset { get; set; }
        public int Size { get; set; }
    }

    /// <summary>
    /// wxapkg 文件头信息
    /// </summary>
    public class WxapkgHeader
    {
        public byte FirstMark { get; set; }
        public uint UnknownInfo { get; set; }
        public uint InfoListLength { get; set; }
        public uint DataLength { get; set; }
        public byte LastMark { get; set; }
        public List<WxapkgFileEntry> Files { get; set; } = new();
    }

    /// <summary>
    /// wxapkg 解包器
    /// </summary>
    public class WxapkgUnpacker
    {
        /// <summary>
        /// 解析 wxapkg 文件头
        /// </summary>
        public static WxapkgHeader ParseHeader(byte[] data)
        {
            var header = new WxapkgHeader();
            
            if (data.Length < 14)
                throw new InvalidDataException("文件太小，不是有效的 wxapkg 文件");

            // 读取文件头 (大端序)
            header.FirstMark = data[0];
            header.UnknownInfo = ReadUInt32BE(data, 1);
            header.InfoListLength = ReadUInt32BE(data, 5);
            header.DataLength = ReadUInt32BE(data, 9);
            header.LastMark = data[13];

            // 验证标记
            if (header.FirstMark != 0xBE || header.LastMark != 0xED)
                throw new InvalidDataException($"无效的 wxapkg 文件标记：0x{header.FirstMark:X2} ... 0x{header.LastMark:X2}");

            // 读取文件列表
            int listOffset = 14;
            uint fileCount = ReadUInt32BE(data, listOffset);
            
            if (fileCount > 10000)
                throw new InvalidDataException($"文件数量异常：{fileCount}");

            listOffset += 4;

            for (int i = 0; i < fileCount; i++)
            {
                uint nameLen = ReadUInt32BE(data, listOffset);
                listOffset += 4;

                if (nameLen > 500 || nameLen == 0)
                    throw new InvalidDataException($"文件名长度异常：{nameLen}");

                string name = Encoding.UTF8.GetString(data, listOffset, (int)nameLen);
                listOffset += (int)nameLen;

                int offset = (int)ReadUInt32BE(data, listOffset);
                listOffset += 4;

                int size = (int)ReadUInt32BE(data, listOffset);
                listOffset += 4;

                header.Files.Add(new WxapkgFileEntry
                {
                    Name = name,
                    Offset = offset,
                    Size = size
                });
            }

            return header;
        }

        /// <summary>
        /// 提取文件到目录
        /// </summary>
        public static async Task ExtractFiles(byte[] data, WxapkgHeader header, string outputDir)
        {
            Directory.CreateDirectory(outputDir);

            foreach (var file in header.Files)
            {
                string filePath = Path.Combine(outputDir, file.Name.TrimStart('/'));
                string? dir = Path.GetDirectoryName(filePath);
                
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                await File.WriteAllBytesAsync(filePath, data.Skip(file.Offset).Take(file.Size).ToArray());
            }
        }

        /// <summary>
        /// 读取大端序 UInt32
        /// </summary>
        private static uint ReadUInt32BE(byte[] data, int offset)
        {
            return (uint)((data[offset] << 24) | 
                         (data[offset + 1] << 16) | 
                         (data[offset + 2] << 8) | 
                         data[offset + 3]);
        }
    }

    /// <summary>
    /// JavaScript 分割器 - 用于分割 app-service.js
    /// </summary>
    public class JsSplitter
    {
        /// <summary>
        /// 分割 app-service.js 到多个文件
        /// </summary>
        public static async Task<List<string>> SplitJsFile(string jsFilePath, string outputDir)
        {
            var extractedFiles = new List<string>();
            string content = await File.ReadAllTextAsync(jsFilePath);

            // 匹配 define('xxx.js',function(...){...});
            var pattern = @"define\(\s*'([^']+)',\s*function\s*\([^)]*\)\s*\{([\s\S]*?)\}\s*\)\s*;?\s*require\(\s*'\1'\s*\)\s*;?";
            var matches = System.Text.RegularExpressions.Regex.Matches(content, pattern);

            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                string fileName = match.Groups[1].Value;
                string fileContent = match.Groups[2].Value;

                // 清理内容
                fileContent = fileContent.Trim();

                // 保存文件
                string filePath = Path.Combine(outputDir, fileName);
                string? dir = Path.GetDirectoryName(filePath);
                
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                await File.WriteAllTextAsync(filePath, fileContent);
                extractedFiles.Add(filePath);
            }

            // 如果没有匹配到，尝试另一种模式
            if (extractedFiles.Count == 0)
            {
                // 匹配 __wxAppCode__['xxx.js'] = function(...) {...}
                var pattern2 = @"__wxAppCode__\[\s*'([^']+)'\s*\]\s*=\s*function\s*\([^)]*\)\s*\{([\s\S]*?)\};";
                var matches2 = System.Text.RegularExpressions.Regex.Matches(content, pattern2);

                foreach (System.Text.RegularExpressions.Match match in matches2)
                {
                    string fileName = match.Groups[1].Value;
                    string fileContent = match.Groups[2].Value;

                    string filePath = Path.Combine(outputDir, fileName);
                    string? dir = Path.GetDirectoryName(filePath);
                    
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    await File.WriteAllTextAsync(filePath, fileContent);
                    extractedFiles.Add(filePath);
                }
            }

            return extractedFiles;
        }
    }

    /// <summary>
    /// 配置文件处理器
    /// </summary>
    public class ConfigProcessor
    {
        /// <summary>
        /// 处理 app-config.json 生成各个页面的 json 文件
        /// </summary>
        public static async Task<Dictionary<string, string>> ProcessAppConfig(string configPath, string outputDir)
        {
            var result = new Dictionary<string, string>();
            
            if (!File.Exists(configPath))
                return result;

            string content = await File.ReadAllTextAsync(configPath);
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;

            // 处理页面配置
            if (root.TryGetProperty("pages", out var pagesProp))
            {
                foreach (var page in pagesProp.EnumerateArray())
                {
                    string pagePath = page.GetString()!;
                    var pageConfig = new Dictionary<string, object>();

                    // 获取该页面的配置
                    if (root.TryGetProperty("page", out var pageObj) && 
                        pageObj.TryGetProperty(pagePath, out var pageConfigObj))
                    {
                        foreach (var prop in pageConfigObj.EnumerateObject())
                        {
                            pageConfig[prop.Name] = JsonElementToObj(prop.Value);
                        }
                    }

                    // 保存页面 json
                    string jsonPath = Path.Combine(outputDir, $"{pagePath}.json");
                    string? dir = Path.GetDirectoryName(jsonPath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    var options = new JsonSerializerOptions 
                    { 
                        WriteIndented = true,
                        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                    };
                    
                    string json = JsonSerializer.Serialize(pageConfig, options);
                    await File.WriteAllTextAsync(jsonPath, json);
                    result[pagePath] = jsonPath;
                }
            }

            // 生成 app.json
            var appConfig = new Dictionary<string, object>();
            
            if (root.TryGetProperty("pages", out var appPages))
            {
                var pagesList = new List<string>();
                foreach (var page in appPages.EnumerateArray())
                    pagesList.Add(page.GetString()!);
                appConfig["pages"] = pagesList;
            }

            if (root.TryGetProperty("window", out var window))
            {
                foreach (var prop in window.EnumerateObject())
                    appConfig[prop.Name] = JsonElementToObj(prop.Value);
            }

            if (root.TryGetProperty("tabBar", out var tabBar))
            {
                var tabBarObj = new Dictionary<string, object>();
                foreach (var prop in tabBar.EnumerateObject())
                    tabBarObj[prop.Name] = JsonElementToObj(prop.Value);
                appConfig["tabBar"] = tabBarObj;
            }

            if (root.TryGetProperty("networkTimeout", out var network))
            {
                var networkObj = new Dictionary<string, object>();
                foreach (var prop in network.EnumerateObject())
                    networkObj[prop.Name] = JsonElementToObj(prop.Value);
                appConfig["networkTimeout"] = networkObj;
            }

            string appJsonPath = Path.Combine(outputDir, "app.json");
            var options2 = new JsonSerializerOptions 
            { 
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            
            string appJson = JsonSerializer.Serialize(appConfig, options2);
            await File.WriteAllTextAsync(appJsonPath, appJson);

            return result;
        }

        private static object? JsonElementToObj(JsonElement element)
        {
            return element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number => element.TryGetInt32(out var i) ? i : element.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                JsonValueKind.Array => element.EnumerateArray().Select(JsonElementToObj).ToList(),
                JsonValueKind.Object => element.EnumerateObject()
                    .ToDictionary(p => p.Name, p => JsonElementToObj(p.Value)),
                _ => element.ToString()
            };
        }
    }
}
