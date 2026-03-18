using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using WxAppUnpacker.Core;

namespace WxAppUnpacker
{
    class Program
    {
        // 解密常量
        private const string SALTS = "saltiest";
        private const string IV_STRING = "the iv: 16 bytes";
        private const int PBKDF2_ITERATIONS = 1000;
        private const int KEY_SIZE = 32;

        static async Task<int> Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;

            if (args.Length == 0)
            {
                PrintHelp();
                return 1;
            }

            string command = args[0].ToLower();

            try
            {
                switch (command)
                {
                    case "decrypt":
                        return await HandleDecrypt(args.Skip(1).ToArray());
                    
                    case "unpack":
                        return await HandleUnpack(args.Skip(1).ToArray());
                    
                    case "auto":
                        return await HandleAuto(args.Skip(1).ToArray());
                    
                    case "--help":
                    case "-h":
                    case "help":
                        PrintHelp();
                        return 0;
                    
                    default:
                        Console.WriteLine($"未知命令：{command}");
                        PrintHelp();
                        return 1;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"错误：{ex.Message}");
                return 1;
            }
        }

        private static void PrintHelp()
        {
            Console.WriteLine(@"微信小程�?wxapkg 文件解密与解包工�?
用法:
  WxAppUnpacker <command> [options]

命令:
  auto <input> [options]     自动解密并解�?wxapkg 文件
  decrypt <input> <output>   解密加密�?wxapkg 文件
  unpack <input> [options]   解包 wxapkg 文件

选项:
  -o, --output <dir>         输出目录
  --wxid <wxid>              小程�?wxid (可�?
  -k, --keep                 保留中间文件
  -v, --verbose              显示详细信息
  -h, --help                 显示帮助

示例:
  WxAppUnpacker auto __APP__.wxapkg -o ./output --wxid wxXXXXXXXXXXXXXXXX
  WxAppUnpacker decrypt __APP__.wxapkg decrypted.wxapkg --wxid wxXXXXXXXXXXXXXXXX
  WxAppUnpacker unpack decrypted.wxapkg -o ./output
");
        }

        private static async Task<int> HandleDecrypt(string[] args)
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("错误：decrypt 命令需要输入和输出文件路径");
                Console.Error.WriteLine("用法：WxAppUnpacker decrypt <input> <output> [--wxid <wxid>] [-v]");
                return 1;
            }

            string inputFile = args[0];
            string outputFile = args[1];
            string? wxid = null;
            bool verbose = false;

            for (int i = 2; i < args.Length; i++)
            {
                if (args[i] == "--wxid" && i + 1 < args.Length)
                {
                    wxid = args[++i];
                }
                else if (args[i] == "-v" || args[i] == "--verbose")
                {
                    verbose = true;
                }
            }

            bool result = await DecryptFile(inputFile, outputFile, wxid, verbose);
            return result ? 0 : 1;
        }

        private static async Task<int> HandleUnpack(string[] args)
        {
            string? inputFile = null;
            string? outputDir = null;
            bool keep = false;
            bool verbose = false;

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "-o" || args[i] == "--output")
                {
                    if (i + 1 < args.Length)
                        outputDir = args[++i];
                }
                else if (args[i] == "-k" || args[i] == "--keep")
                {
                    keep = true;
                }
                else if (args[i] == "-v" || args[i] == "--verbose")
                {
                    verbose = true;
                }
                else if (!args[i].StartsWith("-"))
                {
                    inputFile = args[i];
                }
            }

            if (string.IsNullOrEmpty(inputFile))
            {
                Console.Error.WriteLine("错误：unpack 命令需要输入文件路�?);
                Console.Error.WriteLine("用法：WxAppUnpacker unpack <input> [-o <output>] [-v]");
                return 1;
            }

            bool result = await UnpackFile(inputFile, outputDir, keep, verbose);
            return result ? 0 : 1;
        }

        private static async Task<int> HandleAuto(string[] args)
        {
            string? inputFile = null;
            string? outputDir = null;
            string? wxid = null;
            bool keep = false;
            bool verbose = false;

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "-o" || args[i] == "--output")
                {
                    if (i + 1 < args.Length)
                        outputDir = args[++i];
                }
                else if (args[i] == "--wxid")
                {
                    if (i + 1 < args.Length)
                        wxid = args[++i];
                }
                else if (args[i] == "-k" || args[i] == "--keep")
                {
                    keep = true;
                }
                else if (args[i] == "-v" || args[i] == "--verbose")
                {
                    verbose = true;
                }
                else if (!args[i].StartsWith("-"))
                {
                    inputFile = args[i];
                }
            }

            if (string.IsNullOrEmpty(inputFile))
            {
                Console.Error.WriteLine("错误：auto 命令需要输入文件路�?);
                Console.Error.WriteLine("用法：WxAppUnpacker auto <input> [-o <output>] [--wxid <wxid>] [-v]");
                return 1;
            }

            bool result = await AutoProcess(inputFile, outputDir, wxid, keep, verbose);
            return result ? 0 : 1;
        }

        #region 解密功能

        private static async Task<bool> DecryptFile(string inputFile, string outputFile, string? wxid, bool verbose)
        {
            try
            {
                Console.WriteLine("=== 微信小程�?wxapkg 解密工具 ===");
                Console.WriteLine();

                if (!File.Exists(inputFile))
                {
                    Console.Error.WriteLine($"错误：文件不存在 - {inputFile}");
                    return false;
                }

                byte[] source = await File.ReadAllBytesAsync(inputFile);
                Console.WriteLine($"输入文件：{inputFile}");
                Console.WriteLine($"文件大小：{FormatFileSize(source.Length)}");

                // 检查文件头
                string magic = Encoding.UTF8.GetString(source.Take(6).ToArray());
                Console.WriteLine($"文件头：{magic}");

                if (magic != "V1MMWX")
                {
                    Console.WriteLine("文件未加密或不是 V1MMWX 格式，直接复制文�?..");
                    await File.WriteAllBytesAsync(outputFile, source);
                    Console.WriteLine($"完成！已保存到：{outputFile}");
                    return true;
                }

                // 获取 wxid
                if (string.IsNullOrEmpty(wxid))
                {
                    wxid = ExtractWxidFromPath(inputFile);
                }

                if (string.IsNullOrEmpty(wxid))
                {
                    Console.Error.WriteLine("错误：无法获�?wxid，请使用 --wxid 参数指定�?);
                    Console.Error.WriteLine("示例：WxAppUnpacker decrypt input.wxapkg output.wxapkg --wxid wxXXXXXXXXXXXXXXXX");
                    return false;
                }

                Console.WriteLine($"小程�?wxid: {wxid}");

                if (verbose)
                {
                    Console.WriteLine();
                    Console.WriteLine("解密参数:");
                    Console.WriteLine($"  Salt: {SALTS}");
                    Console.WriteLine($"  IV: {IV_STRING}");
                    Console.WriteLine($"  Iterations: {PBKDF2_ITERATIONS}");
                    Console.WriteLine($"  Key Size: {KEY_SIZE} bytes");
                }

                // 解密
                byte[] decrypted = Decrypt(source, wxid);

                // 保存
                await File.WriteAllBytesAsync(outputFile, decrypted);
                Console.WriteLine();
                Console.WriteLine($"�?解密成功�?);
                Console.WriteLine($"输出文件：{outputFile}");
                Console.WriteLine($"解密后大小：{FormatFileSize(decrypted.Length)}");

                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"错误：{ex.Message}");
                if (verbose)
                {
                    Console.Error.WriteLine($"详细信息：{ex.StackTrace}");
                }
                return false;
            }
        }

        private static byte[] Decrypt(byte[] source, string wxid)
        {
            // 生成密钥
            byte[] key = PBKDF2(wxid, SALTS);
            
            // 解密�?1024 字节（跳�?6 字节文件头）
            byte[] encryptedHeader = source.Skip(6).Take(1024).ToArray();
            byte[] decryptedHeader = AESDecrypt(encryptedHeader, key);

            // 处理剩余数据（XOR 解密�?            int xorKey = Asc(wxid.Substring(wxid.Length - 2, 1));

            byte[] remainingData = source.Skip(1030).ToArray();
            List<byte> decryptedData = new List<byte>();

            // 添加解密后的头部�?023 字节�?            decryptedData.AddRange(decryptedHeader.Take(1023));

            // XOR 解密剩余数据
            for (int i = 0; i < remainingData.Length; i++)
            {
                decryptedData.Add((byte)(remainingData[i] ^ xorKey));
            }

            return decryptedData.ToArray();
        }

        private static byte[] AESDecrypt(byte[] inputdata, byte[] key)
        {
            byte[] iv = Encoding.UTF8.GetBytes(IV_STRING);
            
            using (Aes aes = Aes.Create())
            {
                aes.Key = key;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.None;

                byte[] output = new byte[inputdata.Length];

                using (MemoryStream ms = new MemoryStream(inputdata))
                using (CryptoStream cs = new CryptoStream(ms, aes.CreateDecryptor(), CryptoStreamMode.Read))
                {
                    int bytesRead = cs.Read(output, 0, output.Length);
                    if (bytesRead != output.Length)
                    {
                        throw new Exception("解密时读取数据不完整");
                    }
                }

                return output;
            }
        }

        private static byte[] PBKDF2(string wxid, string salts)
        {
            byte[] saltBytes = Encoding.UTF8.GetBytes(salts);
            return Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(wxid),
                saltBytes,
                PBKDF2_ITERATIONS,
                HashAlgorithmName.SHA1,
                KEY_SIZE
            );
        }

        private static int Asc(string s)
        {
            if (s.Length == 1)
            {
                return Encoding.ASCII.GetBytes(s)[0];
            }
            throw new Exception("String is not valid");
        }

        private static string? ExtractWxidFromPath(string path)
        {
            var match = Regex.Match(path, @"Applet[\\/]([^\\/]+)[\\/]");
            if (match.Success)
            {
                return match.Groups[1].Value;
            }
            return null;
        }

        #endregion

        #region 解包功能

        private static async Task<bool> UnpackFile(string inputFile, string? outputDir, bool keep, bool verbose)
        {
            try
            {
                Console.WriteLine("=== 微信小程�?wxapkg 解包工具 ===");
                Console.WriteLine();

                if (!File.Exists(inputFile))
                {
                    Console.Error.WriteLine($"错误：文件不存在 - {inputFile}");
                    return false;
                }

                // 检查是否为已解密文�?                byte[] header = new byte[6];
                using (var fs = new FileStream(inputFile, FileMode.Open, FileAccess.Read))
                {
                    await fs.ReadAsync(header.AsMemory(0, 6));
                }

                string magic = Encoding.UTF8.GetString(header);
                if (magic == "V1MMWX")
                {
                    Console.Error.WriteLine("错误：文件已加密，请先解密�?);
                    Console.Error.WriteLine("使用 'auto' 命令可自动解密并解包�?);
                    Console.Error.WriteLine("或使�?'decrypt' 命令先解密文件�?);
                    return false;
                }

                // 确定输出目录
                if (string.IsNullOrEmpty(outputDir))
                {
                    string baseName = Path.GetFileNameWithoutExtension(inputFile);
                    outputDir = Path.Combine(Path.GetDirectoryName(inputFile)!, baseName);
                }

                Console.WriteLine($"输入文件：{inputFile}");
                Console.WriteLine($"输出目录：{outputDir}");
                Console.WriteLine();

                // 读取并解�?wxapkg
                byte[] data = await File.ReadAllBytesAsync(inputFile);
                var header_info = WxapkgUnpacker.ParseHeader(data);
                
                Console.WriteLine($"文件数量：{header_info.Files.Count}");
                Console.WriteLine();

                // 提取所有文�?                Console.WriteLine("提取文件�?..");
                await WxapkgUnpacker.ExtractFiles(data, header_info, outputDir!);
                Console.WriteLine($"提取完成！共 {header_info.Files.Count} 个文�?);
                Console.WriteLine();

                // 处理 app-config.json
                string appConfigPath = Path.Combine(outputDir!, "app-config.json");
                if (File.Exists(appConfigPath))
                {
                    Console.WriteLine("处理 app-config.json...");
                    var pageConfigs = await ConfigProcessor.ProcessAppConfig(appConfigPath, outputDir!);
                    Console.WriteLine($"生成 {pageConfigs.Count} 个页面配置文�?);
                    
                    if (!keep)
                    {
                        File.Delete(appConfigPath);
                    }
                }

                // 处理 app-service.js
                string appServicePath = Path.Combine(outputDir!, "app-service.js");
                if (File.Exists(appServicePath))
                {
                    Console.WriteLine();
                    Console.WriteLine("分割 app-service.js...");
                    var jsFiles = await JsSplitter.SplitJsFile(appServicePath, outputDir!);
                    Console.WriteLine($"分割完成！共 {jsFiles.Count} �?JS 文件");
                    
                    // 创建 app.js
                    string appJsPath = Path.Combine(outputDir!, "app.js");
                    await File.WriteAllTextAsync(appJsPath, "// Generated by WxAppUnpacker\nApp({});\n");
                    
                    if (!keep)
                    {
                        File.Delete(appServicePath);
                    }
                }

                // 处理 page-frame.html �?page-frame.js (wxml 反编�?
                string pageFrameHtml = Path.Combine(outputDir!, "page-frame.html");
                string pageFrameJs = Path.Combine(outputDir!, "page-frame.js");
                
                if (File.Exists(pageFrameHtml))
                {
                    Console.WriteLine();
                    Console.WriteLine("反编�?wxml (�?page-frame.html)...");
                    var wxmlFiles = await WxmlDecompiler.DecompileWxml(pageFrameHtml, outputDir!);
                    Console.WriteLine($"反编译完成！�?{wxmlFiles.Count} �?wxml 文件");
                    
                    // 反编译完成后，删除原始的 page-frame.html
                    if (!keep)
                    {
                        try
                        {
                            File.Delete(pageFrameHtml);
                        }
                        catch { }
                    }
                }
                else if (File.Exists(pageFrameJs))
                {
                    Console.WriteLine();
                    Console.WriteLine("反编�?wxml (�?page-frame.js)...");
                    var wxmlFiles = await WxmlDecompiler.DecompileWxml(pageFrameJs, outputDir!);
                    Console.WriteLine($"反编译完成！�?{wxmlFiles.Count} �?wxml 文件");
                }

                // 处理 wxss
                Console.WriteLine();
                Console.WriteLine("处理 wxss...");
                var wxssFiles = await WxssProcessor.ProcessWxss(outputDir!);
                Console.WriteLine($"处理完成！共 {wxssFiles.Count} �?wxss 文件");

                // 创建必要的空文件
                await CreatePlaceholderFiles(outputDir!, header_info.Files);

                Console.WriteLine();
                Console.WriteLine($"�?解包完成�?);
                Console.WriteLine($"输出目录：{outputDir}");

                return true;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"错误：{ex.Message}");
                if (verbose)
                {
                    Console.Error.WriteLine($"详细信息：{ex.StackTrace}");
                }
                return false;
            }
        }

        /// <summary>
        /// 创建必要的占位文件并修正文件扩展�?        /// </summary>
        private static async Task CreatePlaceholderFiles(string outputDir, List<WxapkgFileEntry> files)
        {
            // 查找所有页面（html 文件需要重命名�?wxml），但排�?page-frame.html
            var pageFiles = files.Where(f => 
                (f.Name.EndsWith(".html") || f.Name.EndsWith(".wxml")) && 
                !f.Name.EndsWith("page-frame.html") && 
                !f.Name.EndsWith("page-frame.wxml")
            ).ToList();
            
            foreach (var page in pageFiles)
            {
                // 移除开头的 /
                string pagePath = page.Name.TrimStart('/');
                
                // �?.html 重命名为 .wxml
                if (pagePath.EndsWith(".html"))
                {
                    string oldPath = Path.Combine(outputDir, pagePath);
                    string newPath = Path.Combine(outputDir, pagePath.Replace(".html", ".wxml"));
                    
                    // 检查是否已经存�?wxml 文件（可能已经被反编译出来了�?                    if (File.Exists(newPath))
                    {
                        // 已经存在，删�?html 文件
                        try
                        {
                            File.Delete(oldPath);
                        }
                        catch { }
                        continue;
                    }
                    
                    if (File.Exists(oldPath))
                    {
                        try
                        {
                            File.Move(oldPath, newPath);
                            Console.WriteLine($"Renamed: {pagePath} �?{pagePath.Replace(".html", ".wxml")}");
                        }
                        catch
                        {
                            // 如果移动失败，复制后删除
                            File.Copy(oldPath, newPath);
                            File.Delete(oldPath);
                        }
                    }
                    
                    pagePath = pagePath.Replace(".html", ".wxml");
                }
                
                // 基础路径（不含扩展名�?                string basePath = pagePath.Replace(".wxml", "").Replace(".wxss", "").Replace(".json", "");
                
                // 创建 wxss（如果不存在�?                string wxssPath = Path.Combine(outputDir, $"{basePath}.wxss");
                if (!File.Exists(wxssPath))
                {
                    string? dir = Path.GetDirectoryName(wxssPath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    await File.WriteAllTextAsync(wxssPath, "/* Generated by WxAppUnpacker */\n");
                }
                
                // 创建 json（如果不存在�?                string jsonPath = Path.Combine(outputDir, $"{basePath}.json");
                if (!File.Exists(jsonPath))
                {
                    string? dir = Path.GetDirectoryName(jsonPath);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    await File.WriteAllTextAsync(jsonPath, "{}\n");
                }
            }
        }

        #endregion

        #region 自动模式

        private static async Task<bool> AutoProcess(string inputFile, string? outputDir, string? wxid, bool keep, bool verbose)
        {
            try
            {
                Console.WriteLine("╔════════════════════════════════════════════════════════╗");
                Console.WriteLine("�?    微信小程�?wxapkg 解密解包工具                      �?);
                Console.WriteLine("╚════════════════════════════════════════════════════════╝");
                Console.WriteLine();

                if (!File.Exists(inputFile))
                {
                    Console.Error.WriteLine($"错误：文件不存在 - {inputFile}");
                    return false;
                }

                // 读取文件头检查是否加�?                byte[] header = new byte[6];
                using (var fs = new FileStream(inputFile, FileMode.Open, FileAccess.Read))
                {
                    await fs.ReadAsync(header.AsMemory(0, 6));
                }

                string magic = Encoding.UTF8.GetString(header);
                string tempDecryptedFile = Path.Combine(Path.GetTempPath(), $"decrypted_{Path.GetFileName(inputFile)}");

                try
                {
                    if (magic == "V1MMWX")
                    {
                        // 需要解�?                        Console.WriteLine("📌 检测到加密文件，开始解�?..");
                        Console.WriteLine();

                        if (string.IsNullOrEmpty(wxid))
                        {
                            wxid = ExtractWxidFromPath(inputFile);
                        }

                        if (string.IsNullOrEmpty(wxid))
                        {
                            Console.Error.WriteLine("错误：无法获�?wxid�?);
                            Console.Error.WriteLine("请使�?--wxid 参数指定小程�?ID�?);
                            return false;
                        }

                        var decryptResult = await DecryptFile(inputFile, tempDecryptedFile, wxid, verbose);
                        if (!decryptResult)
                        {
                            return false;
                        }

                        Console.WriteLine();
                        Console.WriteLine("📌 开始解�?..");
                        Console.WriteLine();

                        // 解包解密后的文件
                        var unpackResult = await UnpackFile(tempDecryptedFile, outputDir, keep, verbose);
                        
                        if (!keep)
                        {
                            try
                            {
                                File.Delete(tempDecryptedFile);
                            }
                            catch { }
                        }

                        return unpackResult;
                    }
                    else
                    {
                        // 未加密，直接解包
                        Console.WriteLine("📌 文件未加密，直接解包...");
                        Console.WriteLine();
                        return await UnpackFile(inputFile, outputDir, keep, verbose);
                    }
                }
                finally
                {
                    // 清理临时文件
                    if (!keep && File.Exists(tempDecryptedFile))
                    {
                        try
                        {
                            File.Delete(tempDecryptedFile);
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"错误：{ex.Message}");
                if (verbose)
                {
                    Console.Error.WriteLine($"详细信息：{ex.StackTrace}");
                }
                return false;
            }
        }

        #endregion

        #region 辅助方法

        private static string FormatFileSize(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB" };
            int order = 0;
            double size = bytes;
            while (size >= 1024 && order < sizes.Length - 1)
            {
                order++;
                size /= 1024;
            }
            return $"{size:0.##} {sizes[order]}";
        }

        #endregion
    }
}
