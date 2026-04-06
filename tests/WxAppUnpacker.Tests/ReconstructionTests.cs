using System.Text.Json;
using WxAppUnpacker.Core;
using Xunit;

namespace WxAppUnpacker.Tests;

public sealed class ReconstructionTests
{
    [Fact]
    public async Task ProcessAppConfig_NormalizesPagesAndMarksComponents()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "app-config.json"),
            """
            {
              "entryPagePath": "pages/home/index.html",
              "pages": ["pages/home/index.html"],
              "global": {
                "window": {
                  "navigationBarTitleText": "Demo"
                }
              },
              "tabBar": {
                "list": [
                  {
                    "pagePath": "pages/home/index.html",
                    "text": "Home"
                  }
                ]
              },
              "page": {
                "pages/home/index.html": {
                  "window": {
                    "usingComponents": {
                      "demo-card": "../components/card/index"
                    }
                  }
                }
              }
            }
            """);

        var logicStage = new BundleReconstructionResult
        {
            WorkersDirectory = "workers"
        };
        logicStage.AttachedPageJson["pages/home/index.json"] = new Dictionary<string, object?>
        {
            ["navigationBarTitleText"] = "Attached"
        };

        ConfigReconstructionResult result = await ConfigProcessor.ProcessAppConfig(temp.Path, logicStage);

        Assert.Contains(Path.Combine(temp.Path, "app.json"), result.CreatedFiles);
        Assert.Contains("pages/home/index", result.PagePaths);

        using JsonDocument appJson = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(temp.Path, "app.json")));
        Assert.Equal("pages/home/index", appJson.RootElement.GetProperty("pages")[0].GetString());
        Assert.Equal("pages/home/index", appJson.RootElement.GetProperty("tabBar").GetProperty("list")[0].GetProperty("pagePath").GetString());
        Assert.Equal("workers", appJson.RootElement.GetProperty("workers").GetString());

        string componentJsonPath = Path.Combine(temp.Path, "pages/components/card/index.json");
        using JsonDocument componentJson = JsonDocument.Parse(await File.ReadAllTextAsync(componentJsonPath));
        Assert.True(componentJson.RootElement.GetProperty("component").GetBoolean());

        using JsonDocument pageJson = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(temp.Path, "pages/home/index.json")));
        Assert.Equal("Attached", pageJson.RootElement.GetProperty("navigationBarTitleText").GetString());
    }

    [Fact]
    public async Task ProcessAppConfig_ResolvesTabBarIconDataToExistingAssetPaths()
    {
        using var temp = new TempDirectory();

        string iconPath = Path.Combine(temp.Path, "static", "tab", "home.png");
        Directory.CreateDirectory(Path.GetDirectoryName(iconPath)!);
        byte[] iconBytes = [0x01, 0x02, 0x03, 0x04];
        await File.WriteAllBytesAsync(iconPath, iconBytes);

        string selectedIconPath = Path.Combine(temp.Path, "static", "tab", "home-selected.png");
        byte[] selectedIconBytes = [0x05, 0x06, 0x07, 0x08];
        await File.WriteAllBytesAsync(selectedIconPath, selectedIconBytes);

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "app-config.json"),
            $$"""
            {
              "entryPagePath": "pages/home/index.html",
              "pages": ["pages/home/index.html"],
              "global": {
                "window": {
                  "navigationBarTitleText": "Demo"
                }
              },
              "tabBar": {
                "list": [
                  {
                    "pagePath": "pages/home/index.html",
                    "text": "Home",
                    "iconData": "{{Convert.ToBase64String(iconBytes)}}",
                    "selectedIconData": "{{Convert.ToBase64String(selectedIconBytes)}}"
                  }
                ]
              }
            }
            """);

        ConfigReconstructionResult result = await ConfigProcessor.ProcessAppConfig(temp.Path, new BundleReconstructionResult());
        Assert.Contains(Path.Combine(temp.Path, "app.json"), result.CreatedFiles);

        using JsonDocument appJson = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(temp.Path, "app.json")));
        JsonElement tabItem = appJson.RootElement.GetProperty("tabBar").GetProperty("list")[0];

        Assert.Equal("static/tab/home.png", tabItem.GetProperty("iconPath").GetString());
        Assert.Equal("static/tab/home-selected.png", tabItem.GetProperty("selectedIconPath").GetString());
        Assert.False(tabItem.TryGetProperty("iconData", out _));
        Assert.False(tabItem.TryGetProperty("selectedIconData", out _));
    }

    [Fact]
    public async Task ProcessAppConfig_PreservesTopLevelFieldsAndMergesAttachedAppJson()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "app-config.json"),
            """
            {
              "entryPagePath": "pages/home/index.html",
              "pages": ["pages/home/index.html"],
              "global": {
                "window": {
                  "navigationBarTitleText": "Demo"
                }
              },
              "permission": {
                "scope.userLocation": {
                  "desc": "need location"
                }
              },
              "requiredBackgroundModes": ["location"],
              "renderer": {
                "default": "webview"
              },
              "componentFramework": {
                "default": "exparser"
              },
              "page": {
                "pages/home/index.html": {
                  "window": {}
                }
              }
            }
            """);

        var logicStage = new BundleReconstructionResult();
        logicStage.AttachedPageJson["app.json"] = new Dictionary<string, object?>
        {
            ["sitemapLocation"] = "sitemap.json",
            ["usingComponents"] = new Dictionary<string, object?>
            {
                ["demo-card"] = "/components/demo-card/index"
            }
        };

        ConfigReconstructionResult result = await ConfigProcessor.ProcessAppConfig(temp.Path, logicStage);
        Assert.Contains(Path.Combine(temp.Path, "app.json"), result.CreatedFiles);

        using JsonDocument appJson = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(temp.Path, "app.json")));
        JsonElement root = appJson.RootElement;

        Assert.Equal("pages/home/index", root.GetProperty("pages")[0].GetString());
        Assert.Equal("Demo", root.GetProperty("window").GetProperty("navigationBarTitleText").GetString());
        Assert.Equal("need location", root.GetProperty("permission").GetProperty("scope.userLocation").GetProperty("desc").GetString());
        Assert.Equal("location", root.GetProperty("requiredBackgroundModes")[0].GetString());
        Assert.Equal("webview", root.GetProperty("renderer").GetString());
        Assert.Equal("exparser", root.GetProperty("componentFramework").GetString());
        Assert.Equal("sitemap.json", root.GetProperty("sitemapLocation").GetString());
        Assert.Equal("/components/demo-card/index", root.GetProperty("usingComponents").GetProperty("demo-card").GetString());
        Assert.False(root.TryGetProperty("entryPagePath", out _));
        Assert.False(root.TryGetProperty("page", out _));
        Assert.False(root.TryGetProperty("global", out _));
    }

    [Fact]
    public async Task ProcessAppConfig_StripsInternalAndUnsupportedPageWindowFields()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "app-config.json"),
            """
            {
              "pages": ["pages/home/index.html"],
              "page": {
                "pages/home/index.html": {
                  "window": {
                    "navigationBarTitleText": "Demo",
                    "navigationStyle": "custom",
                    "navigationBarTitleStyle": "#FFFFFFF",
                    "__warning__": "invalid page.json [\"navigationBarTitleStyle\"]"
                  }
                }
              }
            }
            """);

        ConfigReconstructionResult result = await ConfigProcessor.ProcessAppConfig(temp.Path, new BundleReconstructionResult());
        string pageJsonPath = Path.Combine(temp.Path, "pages/home/index.json");

        Assert.Contains(pageJsonPath, result.CreatedFiles);

        using JsonDocument pageJson = JsonDocument.Parse(await File.ReadAllTextAsync(pageJsonPath));
        JsonElement root = pageJson.RootElement;

        Assert.Equal("Demo", root.GetProperty("navigationBarTitleText").GetString());
        Assert.Equal("custom", root.GetProperty("navigationStyle").GetString());
        Assert.False(root.TryGetProperty("navigationBarTitleStyle", out _));
        Assert.False(root.TryGetProperty("__warning__", out _));
    }

    [Fact]
    public async Task ProcessWxss_ReconstructsPageStylesFromPageFrameHtml()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "page-frame.html"),
            """
            <html><body><script>
            var setCssToHead = function(file, _xcInvalid, info) { return function() {}; };
            var _C = [[".shared{height:",[0,20],"}\n"]];
            setCssToHead([])();
            __wxAppCode__['pages/home/index.wxss'] = setCssToHead([".page{color:red}\n",[2,0]], undefined, { path: "./pages/home/index.wxss" });
            </script></body></html>
            """);

        ReconstructionStageResult result = await WxssProcessor.ProcessWxss(temp.Path);
        string outputPath = Path.Combine(temp.Path, "pages/home/index.wxss");
        string diagnostic = string.Join(
            Environment.NewLine,
            result.Failures.Select(failure => $"{failure.SourcePath}|{failure.OutputPath}|{failure.Message}"));

        Assert.True(
            File.Exists(outputPath),
            $"Created files: {string.Join(", ", result.CreatedFiles)}{Environment.NewLine}Failures:{Environment.NewLine}{diagnostic}");

        string css = await File.ReadAllTextAsync(outputPath);

        Assert.Contains(".page{color:red}", css);
        Assert.Contains(".shared{height:20rpx}", css);
    }

    [Fact]
    public async Task ProcessWxss_IgnoresCommonStylesFallbackInitializer()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "page-frame.html"),
            """
            <html><body><script>
            var __COMMON_STYLESHEETS__ = __COMMON_STYLESHEETS__||{};
            var setCssToHead = function(file, _xcInvalid, info) { return function() {}; };
            var _C = __COMMON_STYLESHEETS__;
            setCssToHead([".page{color:red}\n"], undefined, { path: "./app.wxss" })();
            </script></body></html>
            """);

        ReconstructionStageResult result = await WxssProcessor.ProcessWxss(temp.Path);
        string outputPath = Path.Combine(temp.Path, "app.wxss");
        string diagnostic = string.Join(
            Environment.NewLine,
            result.Failures.Select(failure => $"{failure.SourcePath}|{failure.OutputPath}|{failure.Message}"));

        Assert.True(
            File.Exists(outputPath),
            $"Created files: {string.Join(", ", result.CreatedFiles)}{Environment.NewLine}Failures:{Environment.NewLine}{diagnostic}");

        string css = await File.ReadAllTextAsync(outputPath);
        Assert.Contains(".page{color:red}", css);
    }

    [Fact]
    public async Task ReconstructAsync_ExtractsBodiesFromDefineModules()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "app-service.js"),
            """
            define("app.js", function(require, module, exports) {
            "use strict";
            require("./pages/home/index.js");
            });
            define("pages/home/index.js", function(require, module, exports) {
            "use strict";
            module.exports = function() { return "ok"; };
            });
            """);

        BundleReconstructionResult result = await JavaScriptBundleReconstructor.ReconstructAsync(temp.Path);
        string appJs = await File.ReadAllTextAsync(Path.Combine(temp.Path, "app.js"));
        string pageJs = await File.ReadAllTextAsync(Path.Combine(temp.Path, "pages/home/index.js"));

        Assert.Contains(Path.Combine(temp.Path, "app.js"), result.CreatedFiles);
        Assert.DoesNotContain("[native code]", appJs);
        Assert.DoesNotContain("[native code]", pageJs);
        Assert.Contains("require(\"./pages/home/index.js\");" + Environment.NewLine, appJs);
        Assert.Contains("module.exports = function () {" + Environment.NewLine, pageJs);
        Assert.Contains("    return \"ok\";" + Environment.NewLine, pageJs);
        Assert.Contains("module.exports", pageJs);
    }

    [Fact]
    public async Task ReconstructAsync_RecoversDeclaredModuleWhenStrictBraceScanMissesIt()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "app-service.js"),
            """
            define("app.js", function(require, module, exports) {
            "use strict";
            require("./common/vendor.js");
            require("./pages/home/index.js");
            });
            define("common/vendor.js", function(require, module, exports) {
            "use strict";
            var separator = "\\\\";
            module.exports = {
                separator: separator,
                makeRegex: function() {
                    return /a{1,2}/;
                }
            };
            });
            define("pages/home/index.js", function(require, module, exports) {
            "use strict";
            module.exports = function() { return require("./common/vendor.js").separator; };
            });
            """);

        BundleReconstructionResult result = await JavaScriptBundleReconstructor.ReconstructAsync(temp.Path);
        string vendorPath = Path.Combine(temp.Path, "common", "vendor.js");
        string diagnostic = string.Join(Environment.NewLine, result.CreatedFiles);

        Assert.True(
            result.CreatedFiles.Contains(vendorPath, StringComparer.OrdinalIgnoreCase),
            diagnostic);
        Assert.True(File.Exists(vendorPath), diagnostic);

        string vendorJs = await File.ReadAllTextAsync(vendorPath);
        Assert.Contains("var separator", vendorJs);
        Assert.Contains("module.exports", vendorJs);
        Assert.Contains("return /a{1,2}/;", vendorJs);
    }

    [Fact]
    public async Task ReconstructAsync_GuardsMissingUpdateDeviceTypeMutation()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "app-service.js"),
            """
            define("common/main.js", function(require, module, exports) {
            "use strict";
            var r = { default: { state: {}, commit: function(name, value) { return name + value; } } };
            r.default.commit("UPDATE_DEVICETYPE", "routine");
            });
            """);

        BundleReconstructionResult result = await JavaScriptBundleReconstructor.ReconstructAsync(temp.Path);
        string mainPath = Path.Combine(temp.Path, "common", "main.js");

        Assert.Contains(mainPath, result.CreatedFiles);
        string mainJs = await File.ReadAllTextAsync(mainPath);

        Assert.Contains("_mutations.UPDATE_DEVICETYPE", mainJs);
        Assert.Contains(".commit.call(r.default,", mainJs);
        Assert.Contains("r.default.state.vuex_deviceType = \"routine\"", mainJs);
    }

    [Fact]
    public async Task ReconstructAsync_AugmentsLifecycleCleanupForKnownTimerHandles()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "app-service.js"),
            """
            define("pages/exercise/selectroad.js", function(require, module, exports) {
            "use strict";
            module.exports = {
              data: function() {
                return {
                  mIntervalNo: 0,
                  fIntervalNo: 0,
                  againTimeOut: 0,
                  endImgUploadOut: 0
                };
              },
              onUnload: function() {
                clearInterval(this.mIntervalNo);
              },
              methods: {}
            };
            });
            """);

        BundleReconstructionResult result = await JavaScriptBundleReconstructor.ReconstructAsync(temp.Path);
        string pagePath = Path.Combine(temp.Path, "pages", "exercise", "selectroad.js");

        Assert.Contains(pagePath, result.CreatedFiles);
        string pageJs = await File.ReadAllTextAsync(pagePath);

        Assert.Contains("clearInterval(this.fIntervalNo);", pageJs);
        Assert.Contains("clearTimeout(this.againTimeOut);", pageJs);
        Assert.Contains("clearTimeout(this.endImgUploadOut);", pageJs);
        Assert.Contains("onHide: function () {", pageJs);
    }

    [Fact]
    public void Apply_AddsCleanupToTrailingOnUnloadLifecycle()
    {
        const string source =
            """
            module.exports = {
              data: function() {
                return { mIntervalNo: 0, fIntervalNo: 0, againTimeOut: 0, endImgUploadOut: 0 };
              },
              onUnload: function() {
                clearInterval(this.mIntervalNo);
              }
            };
            """;

        string patched = JavaScriptCompatibilityPatcher.Apply(source);

        Assert.Contains("clearInterval(this.fIntervalNo);", patched);
        Assert.Contains("clearTimeout(this.againTimeOut);", patched);
        Assert.Contains("clearTimeout(this.endImgUploadOut);", patched);
        Assert.Contains("onHide: function () {", patched);
    }

    [Fact]
    public async Task ProcessAsync_PatchesExtractedRuntimeJavaScriptFiles()
    {
        using var temp = new TempDirectory();

        string mainPath = Path.Combine(temp.Path, "common", "main.js");
        Directory.CreateDirectory(Path.GetDirectoryName(mainPath)!);
        await File.WriteAllTextAsync(
            mainPath,
            """
            var r = { default: { state: {}, commit: function(name, value) { return name + value; } } };
            r.default.commit("UPDATE_DEVICETYPE", "routine");
            """);

        string pagePath = Path.Combine(temp.Path, "pages", "exercise", "selectroad.js");
        Directory.CreateDirectory(Path.GetDirectoryName(pagePath)!);
        await File.WriteAllTextAsync(
            pagePath,
            """
            module.exports = {
              data: function() {
                return { mIntervalNo: 0, fIntervalNo: 0, againTimeOut: 0, endImgUploadOut: 0 };
              },
              onUnload: function() {
                clearInterval(this.mIntervalNo);
              }
            };
            """);

        ReconstructionStageResult result = await JavaScriptCompatibilityRewriter.ProcessAsync(temp.Path);

        string mainJs = await File.ReadAllTextAsync(mainPath);
        string pageJs = await File.ReadAllTextAsync(pagePath);

        Assert.NotEmpty(result.CreatedFiles);
        Assert.Contains("_mutations.UPDATE_DEVICETYPE", mainJs);
        Assert.Contains("clearInterval(this.fIntervalNo);", pageJs);
        Assert.Contains("clearTimeout(this.againTimeOut);", pageJs);
        Assert.Contains("clearTimeout(this.endImgUploadOut);", pageJs);
        Assert.Contains("onHide: function () {", pageJs);
    }

    [Fact]
    public async Task ReconstructAsync_EmitsWebpackDecompiledSidecars()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "app-service.js"),
            """
            define("pages/home/index.js", function(require, module, exports) {
            (global.webpackJsonp = global.webpackJsonp || []).push([
              ["pages/home/index"],
              {
                249: function(e, n, t) {
                  (function(e, n) {
                    var a = t(4);
                    var r = a(t(250));
                    ((e.__webpack_require_UNI_MP_PLUGIN__ = t), n(r.default));
                  }).call(this, t(1).default, t(2).createPage);
                },
                250: function(e, n, t) {
                  t.r(n);
                  var a = t(251), r = t(253);
                  var u = t(45), i = Object(u.default)(r.default, a.render, a.staticRenderFns, !1, null, "71e217db", null, !1, a.components, void 0);
                  ((i.options.__file = "pages/home/index.vue"), (n.default = i.exports));
                },
                251: function(e, n, t) {
                  t.r(n);
                  var a = t(252);
                  (t.d(n, "render", function() { return a.render; }),
                   t.d(n, "staticRenderFns", function() { return a.staticRenderFns; }),
                   t.d(n, "recyclableRender", function() { return a.recyclableRender; }),
                   t.d(n, "components", function() { return a.components; }));
                },
                252: function(e, n, t) {
                  var a;
                  t.r(n);
                  t.d(n, "render", function() { return r; });
                  t.d(n, "staticRenderFns", function() { return u; });
                  t.d(n, "recyclableRender", function() { return o; });
                  t.d(n, "components", function() { return a; });
                  var r = function() { this.$createElement; this._self._c; }, o = !1, u = [];
                  r._withStripped = !0;
                },
                253: function(e, n, t) {
                  t.r(n);
                  var a = t(254), r = t.n(a);
                  n.default = r.a;
                },
                254: function(e, n, t) {
                  (function(e) {
                    var u = {
                      data: function() { return { avatar: "" }; },
                      methods: {
                        free: function() {
                          e.navigateTo({ url: "../free/index" });
                        }
                      }
                    };
                    n.default = u;
                  }).call(this, t(2).default);
                },
                255: function(e, n, t) {}
              },
              [[249, "common/runtime", "common/vendor"]]
            ]);
            });
            """);

        BundleReconstructionResult result = await JavaScriptBundleReconstructor.ReconstructAsync(temp.Path);

        string decompiledBase = Path.Combine(temp.Path, "decompiled", "pages", "home", "index");
        string metadataPath = decompiledBase + ".meta.json";
        string bootstrapPath = decompiledBase + ".bootstrap.js";
        string componentPath = decompiledBase + ".component.js";
        string scriptPath = decompiledBase + ".script.js";
        string renderPath = decompiledBase + ".render.js";

        Assert.Contains(metadataPath, result.CreatedFiles);
        Assert.Contains(bootstrapPath, result.CreatedFiles);
        Assert.Contains(componentPath, result.CreatedFiles);
        Assert.Contains(scriptPath, result.CreatedFiles);
        Assert.Contains(renderPath, result.CreatedFiles);

        using JsonDocument metadata = JsonDocument.Parse(await File.ReadAllTextAsync(metadataPath));
        Assert.Equal("pages/home/index.vue", metadata.RootElement.GetProperty("vueFile").GetString());
        Assert.Equal("71e217db", metadata.RootElement.GetProperty("scopeId").GetString());
        Assert.Equal("249", metadata.RootElement.GetProperty("bootstrapModuleId").GetString());
        Assert.Equal("254", metadata.RootElement.GetProperty("scriptModuleId").GetString());
        Assert.Equal("252", metadata.RootElement.GetProperty("renderModuleId").GetString());

        string bootstrapJs = await File.ReadAllTextAsync(bootstrapPath);
        string scriptJs = await File.ReadAllTextAsync(scriptPath);
        string renderJs = await File.ReadAllTextAsync(renderPath);

        Assert.Contains("injected call args", bootstrapJs);
        Assert.Contains("createPage", bootstrapJs);
        Assert.Contains("navigateTo", scriptJs);
        Assert.Contains("data: function", scriptJs);
        Assert.Contains("$createElement", renderJs);
    }

    [Fact]
    public async Task AssembleAsync_EmitsPseudoVueWithCleanedScopedArtifacts()
    {
        using var temp = new TempDirectory();

        string decompiledDir = Path.Combine(temp.Path, "decompiled", "pages", "home");
        Directory.CreateDirectory(decompiledDir);

        await File.WriteAllTextAsync(
            Path.Combine(decompiledDir, "index.meta.json"),
            """
            {
              "sourceModule": "pages/home/index.js",
              "vueFile": "pages/home/index.vue",
              "scopeId": "71e217db"
            }
            """);

        await File.WriteAllTextAsync(
            Path.Combine(decompiledDir, "index.script.js"),
            """
            module.exports = {
              methods: {
                free: function() {
                  return "ok";
                }
              }
            };
            """);

        Directory.CreateDirectory(Path.Combine(temp.Path, "pages", "home"));
        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "pages", "home", "index.wxml"),
            """
            <view class="main data-v-71e217db">
              <u-avatar bind:__l="__l" class="data-v-71e217db" vueId="6b3d36ea-1"></u-avatar>
              <input bind:__l="__l" class="field data-v-71e217db" type="text" vueId="6b3d36ea-2"></input>
              <view class="['box','data-v-71e217db',active?'hot':'']"></view>
              <view class="title data-v-71e217db">Home</view>
            </view>
            """);

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "pages", "home", "index.wxss"),
            """
            .main.data-v-71e217db{color:red}
            .main .title.data-v-71e217db{font-size:32rpx}
            """);

        ReconstructionStageResult result = await VueSfcAssembler.AssembleAsync(temp.Path);
        string vuePath = Path.Combine(temp.Path, "decompiled", "pages", "home", "index.vue");

        Assert.Contains(vuePath, result.CreatedFiles);
        Assert.True(File.Exists(vuePath));

        string vue = await File.ReadAllTextAsync(vuePath);
        Assert.Contains("<template>", vue);
        Assert.Contains("<script>", vue);
        Assert.Contains("<style scoped>", vue);
        Assert.Contains("generated from pages/home/index.js", vue);
        Assert.Contains("class=\"main\"", vue);
        Assert.DoesNotContain("data-v-71e217db", vue);
        Assert.DoesNotContain("bind:__l", vue);
        Assert.DoesNotContain("vueId=", vue);
        Assert.Contains("<input class=\"field\" type=\"text\" />", vue);
        Assert.Contains("class=\"['box',active?'hot':'']\"", vue);
        Assert.Contains("module.exports", vue);
        Assert.Contains(".main{color:red}", vue);
    }

    [Fact]
    public async Task DecompileAsync_ReconstructsRootParameterAndTextNodes()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "page-frame.html"),
            """
            <html><body><script>
            var x=['pages/home/index.wxml'];
            function gz$gwx_1(){
            (function(z){var a=11;function Z(ops){z.push(ops)}
            Z([3,'page'])
            Z([3,'Hello'])
            })([]);
            }
            var m0=function(e,s,r,gg){
            var z=gz$gwx_1()
            var root=_n('view')
            _rz(z,root,'class',0,e,s,gg)
            var text=_oz(z,1,e,s,gg)
            _(root,text)
            _(r,root)
            return r
            }
            var e_={};var d_={};
            e_[x[0]]={f:m0,j:[],i:[],ti:[],ic:[]}
            </script></body></html>
            """);

        ReconstructionStageResult result = await WxmlDecompiler.DecompileAsync(Path.Combine(temp.Path, "page-frame.html"), temp.Path);
        string outputPath = Path.Combine(temp.Path, "pages/home/index.wxml");
        string diagnostic = string.Join(
            Environment.NewLine,
            result.Failures.Select(failure => $"{failure.SourcePath}|{failure.OutputPath}|{failure.Message}"));

        Assert.True(
            File.Exists(outputPath),
            $"Created files: {string.Join(", ", result.CreatedFiles)}{Environment.NewLine}Failures:{Environment.NewLine}{diagnostic}");

        string wxml = await File.ReadAllTextAsync(outputPath);

        Assert.Contains("<view class=\"page\">", wxml);
        Assert.Contains("Hello", wxml);
    }

    [Fact]
    public async Task DecompileAsync_EscapesEmbeddedNewlinesAndParenthesizesNestedConditionals()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "page-frame.html"),
            """
            <html><body><script>
            var x=['pages/home/index.wxml'];
            function gz$gwx_1(){
            (function(z){var a=11;function Z(ops){z.push(ops)}
            Z([[2,'+'],[[2,'?:'],[1,true],[1,'A'],[1,'~']],[[2,'+'],[1,' -\n'],[[2,'?:'],[1,false],[1,'B'],[[2,'+'],[1,'~'],[1,'']]]]])
            })([]);
            }
            var m0=function(e,s,r,gg){
            var z=gz$gwx_1()
            var root=_n('view')
            var text=_oz(z,0,e,s,gg)
            _(root,text)
            _(r,root)
            return r
            }
            var e_={};var d_={};
            e_[x[0]]={f:m0,j:[],i:[],ti:[],ic:[]}
            </script></body></html>
            """);

        ReconstructionStageResult result = await WxmlDecompiler.DecompileAsync(Path.Combine(temp.Path, "page-frame.html"), temp.Path);
        string outputPath = Path.Combine(temp.Path, "pages/home/index.wxml");
        string diagnostic = string.Join(
            Environment.NewLine,
            result.Failures.Select(failure => $"{failure.SourcePath}|{failure.OutputPath}|{failure.Message}"));

        Assert.True(
            File.Exists(outputPath),
            $"Created files: {string.Join(", ", result.CreatedFiles)}{Environment.NewLine}Failures:{Environment.NewLine}{diagnostic}");

        string wxml = await File.ReadAllTextAsync(outputPath);

        Assert.Contains("(true?'A':'~')", wxml);
        Assert.Contains("' -\\n'", wxml);
        Assert.Contains("(false?'B':'~'+'')", wxml);
        Assert.DoesNotContain("' -" + Environment.NewLine, wxml);
    }

    [Fact]
    public async Task DecompileAsync_RendersComponentPropsAsBindingsInsteadOfRawStrings()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "page-frame.html"),
            """
            <html><body><script>
            var x=['pages/home/index.wxml'];
            function gz$gwx_1(){
            (function(z){function Z(ops){z.push(ops)}
            Z([[7],[3,'show']]);
            Z([3,"['default']"]);
            })([]);
            }
            var m0=function(e,s,r,gg){
            var z=gz$gwx_1()
            var node=_n('u-popup')
            _rz(z,node,'value',0,e,s,gg)
            _rz(z,node,'vueSlots',1,e,s,gg)
            _(r,node)
            return r
            }
            var e_={};var d_={};
            e_[x[0]]={f:m0,j:[],i:[],ti:[],ic:[]}
            </script></body></html>
            """);

        ReconstructionStageResult result = await WxmlDecompiler.DecompileAsync(Path.Combine(temp.Path, "page-frame.html"), temp.Path);
        string outputPath = Path.Combine(temp.Path, "pages/home/index.wxml");
        string diagnostic = string.Join(
            Environment.NewLine,
            result.Failures.Select(failure => $"{failure.SourcePath}|{failure.OutputPath}|{failure.Message}"));

        Assert.True(
            File.Exists(outputPath),
            $"Created files: {string.Join(", ", result.CreatedFiles)}{Environment.NewLine}Failures:{Environment.NewLine}{diagnostic}");

        string wxml = await File.ReadAllTextAsync(outputPath);

        Assert.Contains("value=\"{{show}}\"", wxml);
        Assert.Contains("vueSlots=\"{{['default']}}\"", wxml);
    }

    [Fact]
    public async Task DecompileAsync_PreservesStaticUrlsButBindsMemberExpressions()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "page-frame.html"),
            """
            <html><body><script>
            var x=['pages/home/index.wxml'];
            function gz$gwx_1(){
            (function(z){function Z(ops){z.push(ops)}
            Z([3,'https://example.com/icon.png']);
            Z([3,'item.name']);
            })([]);
            }
            var m0=function(e,s,r,gg){
            var z=gz$gwx_1()
            var image=_n('image')
            _rz(z,image,'src',0,e,s,gg)
            _(r,image)
            var input=_n('input')
            _rz(z,input,'value',1,e,s,gg)
            _(r,input)
            return r
            }
            var e_={};var d_={};
            e_[x[0]]={f:m0,j:[],i:[],ti:[],ic:[]}
            </script></body></html>
            """);

        ReconstructionStageResult result = await WxmlDecompiler.DecompileAsync(Path.Combine(temp.Path, "page-frame.html"), temp.Path);
        string outputPath = Path.Combine(temp.Path, "pages/home/index.wxml");
        string diagnostic = string.Join(
            Environment.NewLine,
            result.Failures.Select(failure => $"{failure.SourcePath}|{failure.OutputPath}|{failure.Message}"));

        Assert.True(
            File.Exists(outputPath),
            $"Created files: {string.Join(", ", result.CreatedFiles)}{Environment.NewLine}Failures:{Environment.NewLine}{diagnostic}");

        string wxml = await File.ReadAllTextAsync(outputPath);

        Assert.Contains("src=\"https://example.com/icon.png\"", wxml);
        Assert.DoesNotContain("src=\"{{https://example.com/icon.png}}\"", wxml);
        Assert.Contains("value=\"{{item.name}}\"", wxml);
    }

    [Fact]
    public async Task DecompileAsync_PreservesStaticUrlsInMzAttributeArrays()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "page-frame.html"),
            """
            <html><body><script>
            var x=['pages/home/index.wxml'];
            function gz$gwx_1(){
            (function(z){var a=11;function Z(ops){z.push(ops)}
            Z([3,'main data-v-demo']);
            Z([3,'__l']);
            Z([3,'data-v-demo']);
            Z([3,'normal']);
            Z([3,'https://example.com/icon.png']);
            Z([3,'36']);
            Z([3,'demo-1']);
            })([]);
            }
            var m0=function(e,s,r,gg){
            var z=gz$gwx_1()
            var root=_mz(z,'u-icon',['bind:__l',1,'class',1,'color',2,'name',3,'size',4,'vueId',5],[],e,s,gg)
            _(r,root)
            return r
            }
            var e_={};var d_={};
            e_[x[0]]={f:m0,j:[],i:[],ti:[],ic:[]}
            </script></body></html>
            """);

        ReconstructionStageResult result = await WxmlDecompiler.DecompileAsync(Path.Combine(temp.Path, "page-frame.html"), temp.Path);
        string outputPath = Path.Combine(temp.Path, "pages/home/index.wxml");
        string diagnostic = string.Join(
            Environment.NewLine,
            result.Failures.Select(failure => $"{failure.SourcePath}|{failure.OutputPath}|{failure.Message}"));

        Assert.True(
            File.Exists(outputPath),
            $"Created files: {string.Join(", ", result.CreatedFiles)}{Environment.NewLine}Failures:{Environment.NewLine}{diagnostic}");

        string wxml = await File.ReadAllTextAsync(outputPath);

        Assert.Contains("bind:__l=\"__l\"", wxml);
        Assert.Contains("class=\"data-v-demo\"", wxml);
        Assert.Contains("color=\"normal\"", wxml);
        Assert.Contains("name=\"https://example.com/icon.png\"", wxml);
        Assert.DoesNotContain("name=\"{{https://example.com/icon.png}}\"", wxml);
    }

    [Fact]
    public async Task DecompileAsync_WrapsObjectLiteralAttributesWithoutTripleBraces()
    {
        using var temp = new TempDirectory();

        await File.WriteAllTextAsync(
            Path.Combine(temp.Path, "page-frame.html"),
            """
            <html><body><script>
            var x=['pages/home/index.wxml'];
            function gz$gwx_1(){
            (function(z){var a=11;function Z(ops){z.push(ops)}
            Z([3,'__l']);
            Z([[8],'background',[1,'#FFFFFF']]);
            Z([3,'self-nav']);
            Z([1,false]);
            Z([3,'开始锻炼']);
            Z([3,'white']);
            Z([3,'demo-1']);
            Z([3,"['default']"]);
            })([]);
            }
            var m0=function(e,s,r,gg){
            var z=gz$gwx_1()
            var node=_mz(z,'u-navbar',['background',1,'bind:__l',1,'class',2,'isBack',3,'title',4,'titleColor',5,'vueId',6,'vueSlots',7],[],e,s,gg)
            _(r,node)
            return r
            }
            var e_={};var d_={};
            e_[x[0]]={f:m0,j:[],i:[],ti:[],ic:[]}
            </script></body></html>
            """);

        ReconstructionStageResult result = await WxmlDecompiler.DecompileAsync(Path.Combine(temp.Path, "page-frame.html"), temp.Path);
        string outputPath = Path.Combine(temp.Path, "pages/home/index.wxml");
        string diagnostic = string.Join(
            Environment.NewLine,
            result.Failures.Select(failure => $"{failure.SourcePath}|{failure.OutputPath}|{failure.Message}"));

        Assert.True(
            File.Exists(outputPath),
            $"Created files: {string.Join(", ", result.CreatedFiles)}{Environment.NewLine}Failures:{Environment.NewLine}{diagnostic}");

        string wxml = await File.ReadAllTextAsync(outputPath);

        Assert.Contains("background=\"{{ {background:'#FFFFFF'} }}\"", wxml);
        Assert.DoesNotContain("background=\"{{{background:'#FFFFFF'}}}\"", wxml);
    }

    [Fact]
    public async Task SourceReconstructionPipeline_PreservesRawLogicBundleOnFailure()
    {
        using var temp = new TempDirectory();

        string bundlePath = Path.Combine(temp.Path, "app-service.js");
        await File.WriteAllTextAsync(bundlePath, "var noop = true;");

        ReconstructionRunResult run = await ReconstructionPipeline.RunAsync(
            temp.Path,
            Array.Empty<WxapkgFileEntry>(),
            keepAllRawArtifacts: false);

        Assert.True(File.Exists(bundlePath));
        Assert.Contains(bundlePath, run.PreservedSourceArtifacts);
        Assert.Contains(run.Failures, failure => failure.SourcePath == bundlePath);
    }

    [Fact]
    public async Task SourceReconstructionPipeline_RemovesLegacyDecompiledDirectoriesBeforeRun()
    {
        using var temp = new TempDirectory();

        string legacyDir = Path.Combine(temp.Path, "__decompiled__");
        string currentDir = Path.Combine(temp.Path, "decompiled");
        Directory.CreateDirectory(legacyDir);
        Directory.CreateDirectory(currentDir);
        await File.WriteAllTextAsync(Path.Combine(legacyDir, "stale.txt"), "legacy");
        await File.WriteAllTextAsync(Path.Combine(currentDir, "stale.txt"), "current");

        await ReconstructionPipeline.RunAsync(
            temp.Path,
            Array.Empty<WxapkgFileEntry>(),
            keepAllRawArtifacts: false);

        Assert.False(Directory.Exists(legacyDir));
        Assert.False(Directory.Exists(currentDir));
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wxappunpacker-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
