"""Check a published self-contained WS Nexus Windows directory or ZIP, without loading any DLL."""
import argparse
from collections import defaultdict
import hashlib
import json
from pathlib import Path
import struct
import xml.etree.ElementTree as ET
import zipfile


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def number(data, pos, fmt='I'):
    return struct.unpack_from('<' + fmt, data, pos)[0]


class PE:
    """Read directory entries by RVA. A raw string match cannot prove the manifest is active."""
    def __init__(self, name, data):
        self.data = data
        header = number(data, 60)
        require(data[:2] == b'MZ' and data[header:header+4] == b'PE\0\0', f'{name} 格式不正确')
        machine = number(data, header+4, 'H')
        opt = header+24
        is64 = number(data, opt, 'H') == 0x20b
        self.directories = opt + (112 if is64 else 96)
        sections = opt + number(data, header+20, 'H')
        self.sections = []
        for i in range(number(data, header+6, 'H')):
            rva, size, offset = struct.unpack_from('<III', data, sections+40*i+12)
            require(offset+size <= len(data), f'{name} 文件不完整')
            self.sections.append((rva, size, offset))
        # Managed AnyCPU libraries use the i386 PE header, including on x64.
        clr = self.directory(14)
        managed = not is64 and machine == 0x14c and clr and number(data, self.offset(clr)+16) & 3 == 1
        require((machine == 0x8664 and is64) or managed, f'{name} 不能在 x64 进程中加载')
        self.managed = managed
        self.gui = number(data, opt+68, 'H') == 2

    def offset(self, address):
        for rva, size, pos in self.sections:
            if rva <= address < rva+size:
                return address-rva+pos
        raise ValueError('PE 目录地址超出文件范围')

    def directory(self, index):
        return number(self.data, self.directories+index*8)

    def imports(self):
        for index, stride, field in [(1,20,12),(13,32,4)]:
            if not self.directory(index):
                continue
            p = self.offset(self.directory(index))
            while (rva := number(self.data, p+field)):
                start = self.offset(rva)
                yield self.data[start:self.data.index(b'\0',start)].decode('ascii').lower()
                p += stride

    def exports(self):
        if not self.directory(0):
            return
        table = self.offset(self.directory(0))
        names = self.offset(number(self.data, table+32))
        for i in range(number(self.data, table+24)):
            start = self.offset(number(self.data, names+i*4))
            yield self.data[start:self.data.index(b'\0',start)].decode('ascii')

    def manifest(self):
        base = self.offset(self.directory(2))
        pos = base
        for key in (24, 1, None):  # RT_MANIFEST, CREATEPROCESS_MANIFEST_RESOURCE_ID, language
            count = number(self.data, pos+12, 'H') + number(self.data, pos+14, 'H')
            for i in range(count):
                rid, entry = struct.unpack_from('<II',self.data,pos+16+i*8)
                if key is None or rid == key:
                    pos = base + (entry & 0x7fffffff)
                    break
            else:
                raise ValueError('可执行文件没有启动清单')
        start = self.offset(number(self.data,pos))
        data = self.data[start:start+number(self.data,pos+4)]
        if data.startswith((b'\xff\xfe', b'\xfe\xff')):
            return ET.fromstring(data.decode('utf-16').rstrip('\0'))
        return ET.fromstring(data.rstrip(b'\0'))


def check_installer(files, get, code):
    marker = '--install-local'.encode('utf-16le') in code
    if not marker and not {'install.cmd', 'rollback.cmd', 'nexus.files.sha256'}.intersection(files):
        return  # Older portable releases.
    for action in ['install', 'rollback']:
        arg = '--'+action+'-local'
        cmd = get(action+'.cmd')
        require(arg.encode('utf-16le') in code and b'start "" /wait "%~dp0Nexus.Windows.exe" '+arg.encode() in cmd
                and b'if "%errorlevel%"=="0"' in cmd, '本机安装入口不匹配 '+action)
    # AssemblyMetadata serializes each SHA-256 value as a 64-byte UTF-8 string.
    pins = {'device/node.exe': b'DeviceNodeSHA256@', 'device/login.mjs': b'DeviceScriptSHA256@'}
    packaged = set()
    for line in get('nexus.files.sha256').decode('utf-8-sig').splitlines():
        digest, _, name = line.partition('  ')
        name = name.replace('\\', '/').casefold()
        require(name not in packaged and ':' not in name and all(p and p.rstrip(' .')==p for p in name.split('/')),
                '安装清单路径无效 '+name)
        if name.startswith('device/'):
            require(name in {'device/login.mjs','device/licenses.txt','device/node.exe','device/node-license.txt'},
                    '安装清单包含未知设备组件 '+name)
        else:
            require(name.endswith(('.dll','.exe','.winmd','.cmd','.json','.png','.pri','.xbf','.html','.mui','.pdb','.config')),
                    '安装清单包含非程序文件 '+name)
        require(hashlib.sha256(get(name)).hexdigest().upper()==digest, '安装清单校验不符 '+name)
        packaged.add(name)
        if name in pins:
            require(pins[name] + digest.encode('ascii') in code, '组件与入口程序内嵌摘要不符 '+name)
    for name, pin in pins.items():
        require(pin not in code or name in packaged, '缺少入口程序指定的设备组件 '+name)
    require(('device/login.mjs' in packaged)==('device/licenses.txt' in packaged) and
            ('device/node.exe' in packaged)==('device/node-license.txt' in packaged) and
            ('device/node.exe' not in packaged or 'device/login.mjs' in packaged), '设备组件或许可文件不完整')
    extras = {n for n in files if n.endswith('/') or (
        n.startswith('notices/') and n.count('/')==1 and n.endswith(('.txt','.md')))}
    unexpected = files.keys() - packaged - extras - {'先读我.txt', 'nexus.files.sha256'}
    require(not unexpected,'安装清单没有覆盖 ' + ', '.join(sorted(unexpected)))
    print('已核对本机安装及回退入口和', len(packaged), '项文件摘要。')


def embedded_html(code):
    begin = code.index(b'<!doctype html>')
    return code[begin:begin+number(code,begin-4)]


def check(entries, read):
    files = {n.casefold(): n for n in entries}
    require(len(files) == len(entries), '存在同名 Windows 文件')
    def get(path):
        require(path.casefold() in files, '缺少 ' + path)
        return read(files[path.casefold()])

    app = 'Nexus.Windows'
    runtime = json.loads(get(app+'.runtimeconfig.json'))['runtimeOptions']
    require(any(v['name']=='Microsoft.NETCore.App' for v in runtime.get('includedFrameworks', [])),
            '未随程序附带 .NET 运行时')
    deps = json.loads(get(app+'.deps.json'))
    target = deps['runtimeTarget']['name']
    require(target.endswith('/win-x64'), '发布目标不是 win-x64')
    required = {'hostfxr.dll','hostpolicy.dll','coreclr.dll','e_sqlcipher.dll','webview2loader.dll',
                'microsoft.web.webview2.core.dll','microsoft.ui.xaml.dll','microsoft.ui.xaml.controls.dll',
                'microsoft.ui.xaml.resources.19h1.dll','microsoft.ui.xaml.resources.common.dll',
                'microsoft.ui.xaml.internal.dll','microsoft.windows.applicationmodel.resources.dll',
                'microsoft.windowsappruntime.dll','microsoft.ui.xaml/assets/noiseasset_256x256_png.png',
                'zh-cn/microsoft.ui.xaml.dll.mui','en-us/microsoft.ui.xaml.dll.mui'}
    for dep in deps['targets'][target].values():
        for category in ('runtime','native'):
            required.update(path.split('/')[-1].casefold() for path in dep.get(category, {}))
    missing = required-files.keys()
    require(not missing,'发布依赖缺失 ' + ', '.join(sorted(missing)))
    exe = PE(app+'.exe', get(app+'.exe'))
    require(exe.gui and not exe.managed and b'Nexus.Windows.dll\0' in exe.data, '应用宿主不正确')
    manifest = exe.manifest()
    classes = {}
    for file in manifest.findall('{*}file'):
        server = file.attrib['name'].casefold()
        require(server in files, '清单缺失组件 ' + server)
        for item in file.findall('{urn:schemas-microsoft-com:winrt.v1}activatableClass'):
            classes[item.attrib['name']] = server
    for cls in ['Microsoft.UI.Xaml.Application','Microsoft.UI.Xaml.Controls.WebView2',
                'Microsoft.UI.Xaml.Controls.XamlControlsResources','Microsoft.Windows.AppLifecycle.AppInstance',
                'Microsoft.Web.WebView2.Core.CoreWebView2Environment','Microsoft.UI.Dispatching.DispatcherQueue']:
        require(cls in classes, '启动清单未注册 ' + cls)
    level = manifest.find('.//{*}requestedExecutionLevel')
    require(level is not None and level.get('level') == 'asInvoker', '权限声明不符')
    code = get(app+'.dll')
    html = embedded_html(code)
    require(b'WS-Nexus.html' in code and html.rstrip().endswith(b'</html>') and
            all(x in html for x in (b'session.status',b'window.nexusReply',b'window.chrome',b'desk.version')),
            '内嵌工作区缺失或不完整')
    require(b'WindowsAppRuntime_EnsureIsLoaded' in code, '缺少 Windows App SDK 本机初始化')
    require(b'data-trial' not in html.partition(b'<head>')[0], '桌面包不应使用网页试用入口')
    if '--check-startup'.encode('utf-16le') in code:
        launcher = get('Check-Startup.cmd')
        require(b'--check-startup' in launcher and b'WSNEXUS_QA_ONLY=1' in launcher,
                '启动检查脚本缺少隔离参数')
        check_report = 'WSNEXUS_CHECK_ID'.encode('utf-16le') in code
        require(check_report == (b'WSNEXUS_CHECK_ID' in launcher), '启动脚本与桌面程序的检查功能版本不一致')
    indexes = ['Microsoft.UI.pri','Microsoft.UI.Xaml.Controls.pri',
               'Microsoft.WindowsAppRuntime.pri','Microsoft.Windows.Workloads.pri']
    if 'nexus.files.sha256' in files:
        require('resources.pri' in files, '缺少 WinUI 应用资源索引 resources.pri，请在 Windows 上构建完整安装包')
        require(b'IXamlMetadataProvider' in code and b'XamlControlsXamlMetaDataProvider' in code,
                '缺少 WinUI XAML 类型提供器')
    if 'resources.pri' in files:
        indexes.append('resources.pri')
    for resource in indexes:
        data = get(resource)
        require(data[:8] in (b'mrm_pri1',b'mrm_pri2') and data[:8] == data[-8:] and
                number(data,12) == len(data) == number(data,len(data)-12),
                resource+' 资源索引损坏')
    external = defaultdict(list)
    symbols = defaultdict(set)
    for server in classes.values():
        symbols[server].add('DllGetActivationFactory')
    symbols['e_sqlcipher.dll'].update(['sqlite3_key','sqlite3_open_v2'])
    symbols['webview2loader.dll'].add('CreateCoreWebView2EnvironmentWithOptions')
    symbols['microsoft.windowsappruntime.dll'].add('WindowsAppRuntime_EnsureIsLoaded')
    # This unreferenced ARM64 companion ships beside the SDK's x64 Workloads resource DLL.
    optional = 'microsoft.windows.workloads.resources_ec.dll'
    require(optional not in required | set(classes.values()), 'ARM64 资源被错误选为启动依赖')
    for key,name in files.items():
        if not key.endswith(('.dll','.exe')) or key == optional:
            continue
        pe = PE(name,get(name))
        if key in symbols:
            missing = symbols[key] - set(pe.exports())
            require(not pe.managed and not missing, f'{name} 原生导出不完整 {missing}')
        for dll in pe.imports():
            require(dll != optional, f'{name} 导入了 ARM64 资源')
            if dll not in files and not dll.startswith(('api-ms-', 'ext-ms-')):
                external[dll].append(name)
    print('已核对', len(required),'项发布依赖、',len(classes),'个 WinRT 注册、启动资源和内嵌页面。')
    # Ordinary and delay-loaded system imports observed in the pinned Windows 11 x64 runtime.
    system = set('''advapi32 bcp47langs bcp47mrm bcrypt comctl32 crypt32 d2d1 d3d11 d3d12
        d3dcompiler_47 dbghelp dcomp dwmapi dwrite dxcore dxgi elscore gdi32 icu imm32 iphlpapi
        kernel32 mscms mscoree ninput ntdll ole32 oleaut32 profapi propsys rometadata rpcrt4
        secur32 setupapi shcore shell32 shlwapi sspicli uiautomationcore urlmon user32 userenv
        usp10 uxtheme version windowscodecs winmm ws2_32 xmllite'''.split())
    for dll, callers in external.items():
        require(dll.removesuffix('.dll') in system, f'{callers[0]} 引用未打包的新依赖 {dll}，请核实来源')
    check_installer(files,get,code)
    print('系统提供的常规及延迟加载组件', len(external), '项。')
    print('应用专用资源索引', '有' if 'resources.pri' in files else '无，保留 SDK 资源索引')
    print('静态核对完成。仍需在 Windows 11 x64 实测 WebView2 和示例工作区。')


def main(path):
    if path.is_dir():
        return check([p.relative_to(path).as_posix() for p in path.rglob('*') if p.is_file()],
                     lambda name: (path/name).read_bytes())
    with zipfile.ZipFile(path) as archive:
        require(archive.testzip() is None,'压缩包 CRC 不符')
        check(archive.namelist(), archive.read)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('package', type=Path)
    try:
        main(parser.parse_args().package)
    except (OSError, ValueError, KeyError, ET.ParseError, struct.error, zipfile.BadZipFile) as error:
        raise SystemExit(f'Windows 包检查失败，{error}')
