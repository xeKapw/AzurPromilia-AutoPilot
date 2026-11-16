"""首次资源准备：可信清单、单工作器、同源HTTPS/内置文件及不可覆盖安装。"""
from __future__ import annotations

from copy import deepcopy
import hashlib
import io
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import ssl
import threading
from urllib.error import HTTPError, URLError
from urllib.parse import urlsplit
from urllib.request import build_opener, ProxyHandler, HTTPRedirectHandler, Request

from skibo.map_download import assemble, validate_recipe, valid_digest
from skibo.resource_https import PublicDNS, PinnedHTTPSHandler

MAX_BYTES = 1024 * 1024 * 1024
IDENTITY = re.compile(r'^[a-z0-9][a-z0-9._-]{0,63}$')
RETRY_HTTP = frozenset({429,500,502,503,504})
SAFE_TLS_REASONS = frozenset({'WRONG_VERSION_NUMBER','UNSUPPORTED_PROTOCOL','NO_PROTOCOLS_AVAILABLE',
    'TLSV1_ALERT_PROTOCOL_VERSION','TLSV1_ALERT_INTERNAL_ERROR','SSLV3_ALERT_HANDSHAKE_FAILURE',
    'CERTIFICATE_VERIFY_FAILED','UNEXPECTED_EOF_WHILE_READING','DECRYPTION_FAILED_OR_BAD_RECORD_MAC',
    'BAD_RECORD_TYPE','BAD_LENGTH','NO_SHARED_CIPHER'})


class ResourceNetworkError(ValueError):
    """只携带类型/HTTP状态，不向API泄漏URL、查询令牌或本机路径。"""


def _network_cause(exc):
    for _ in range(8):
        if isinstance(exc,URLError) and not isinstance(exc,HTTPError) and isinstance(exc.reason,BaseException):
            exc=exc.reason
        else:break
    return exc


def _retry_network(exc):
    cause=_network_cause(exc)
    if isinstance(cause,(ssl.SSLEOFError,ssl.SSLZeroReturnError)):return True
    if isinstance(cause,(ssl.SSLError,ssl.CertificateError,InterruptedError,ValueError,PermissionError,FileNotFoundError,FileExistsError)):
        return False
    if isinstance(cause,HTTPError):return cause.code in RETRY_HTTP
    return isinstance(cause,(OSError,URLError,TimeoutError))


def _network_message(exc):
    cause=_network_cause(exc)
    if isinstance(cause,ssl.SSLEOFError):kind='TLS连接中断(SSLEOFError)'
    elif isinstance(cause,ssl.SSLZeroReturnError):kind='TLS连接中断(SSLZeroReturnError)'
    elif isinstance(cause,(ssl.SSLCertVerificationError,ssl.CertificateError)):kind='TLS证书验证失败(SSLCertVerificationError)'
    elif isinstance(cause,ssl.SSLError):
        reason=getattr(cause,'reason',None)
        reason=reason if isinstance(reason,str) and reason in SAFE_TLS_REASONS else 'OTHER'
        kind='TLS协议或握手失败(SSLError; reason='+reason+')'
    elif isinstance(cause,HTTPError):kind='HTTP '+str(cause.code) if type(cause.code) is int else 'HTTP错误'
    else:
        name=type(cause).__name__
        kind=name if re.fullmatch(r'[A-Za-z_][A-Za-z0-9_]{0,63}',name) else '网络异常'
    return '地图瓦片网络读取失败（'+kind+'）；未安装，可重新准备。'


def safe_path(root, relative):
    if not isinstance(relative, str) or not relative:
        raise ValueError('资源路径无效')
    value = PurePosixPath(relative)
    if value.is_absolute() or value.as_posix() != relative or any(p in ('.', '..') for p in value.parts) or '\\' in relative or ':' in relative:
        raise ValueError('资源路径越界')
    if any(p.endswith((' ', '.')) or p.upper().split('.')[0] in {'CON','PRN','AUX','NUL',*(f'COM{i}' for i in range(1,10)),*(f'LPT{i}' for i in range(1,10))} for p in value.parts):
        raise ValueError('资源路径含保留名')
    root = Path(root).resolve()
    for index in range(1, len(value.parts)+1):
        part = root.joinpath(*value.parts[:index])
        if part.is_symlink() or getattr(part, 'is_junction', lambda:False)():
            raise ValueError('资源路径不可包含链接')
    return root.joinpath(*value.parts)


def install_path(relative):
    return (relative.startswith(('assets/map/', 'assets/images/', 'local-ocr/'))
            or relative == 'assets/coco_annotations.json') and Path(relative).suffix.lower() in {'.json','.png','.jpg','.jpeg','.webp','.bin','.onnx','.txt'}


class ResourceSetup:
    def __init__(self, root, resources, *, readonly=True, is_busy=lambda:False):
        self.root, self.resources = Path(root).resolve(), Path(resources).resolve()
        self.readonly, self.is_busy = readonly, is_busy
        self._lock = threading.RLock()
        self._cancel = threading.Event()
        self._thread = None
        self._state = 'idle'
        self._error = ''
        self._progress = dict(bytes=0,total=0)
        self._verified_files = {}
        self._packages, self._hosts = [], set()
        self._catalog_state, self._hint = 'configuration_required', '尚未配置可下载资源。可先通过地图管理导入本地地图。'
        self._dns=PublicDNS(())
        self._load()

    def _load(self):
        try:
            path=safe_path(self.resources,'resources/setup-catalog.json')
            if not path.exists():return
            if path.stat().st_size>1_000_000:raise ValueError('资源清单超限')
            raw=json.loads(path.read_text(encoding='utf-8'))
            if not isinstance(raw,dict) or raw.get('schema')!=1 or not isinstance(raw.get('packages'),list) or len(raw['packages'])>16:raise ValueError('资源清单格式无效')
            hosts=raw.get('download_hosts',[])
            if not isinstance(hosts,list) or any(not isinstance(h,str) or not re.fullmatch(r'[a-z0-9.-]+',h) or h in ('localhost',) for h in hosts):raise ValueError('资源下载域名无效')
            self._hosts=set(hosts)
            self._dns=PublicDNS(hosts)
            ids, destinations=set(),set()
            for package in raw['packages']:
                item=deepcopy(package)
                if not isinstance(item,dict):raise ValueError('资源包身份无效')
                if not IDENTITY.fullmatch(item.get('id','')) or item['id'] in ids or not IDENTITY.fullmatch(item.get('version','')):raise ValueError('资源包身份无效')
                if item.get('kind') not in ('map','ocr','icons','templates') or not isinstance(item.get('files'),list) or not 1<=len(item['files'])<=512:raise ValueError('资源包内容无效')
                ids.add(item['id'])
                for entry in item['files']:
                    if not isinstance(entry,dict):raise ValueError('资源文件条目无效')
                    relative=entry.get('path','')
                    safe_path(self.root,relative)
                    if not install_path(relative) or relative.casefold() in destinations:raise ValueError('资源目标重复或不允许')
                    destinations.add(relative.casefold())
                    if type(entry.get('size')) is not int or not 0<entry['size']<=MAX_BYTES or not valid_digest(entry.get('sha256')):raise ValueError('资源大小或校验值无效')
                    kind=entry.get('kind','file')
                    if kind=='tile_recipe':
                        if (item['kind']!='map' or not relative.startswith('assets/map/') or not relative.endswith('.png')
                                or 'url' in entry or 'bundled_path' in entry):raise ValueError('地图瓦片输出或来源无效')
                        validate_recipe(entry,validate_url=lambda url:self._url(url,resolve=False),max_bytes=MAX_BYTES)
                    elif kind=='file':
                        if 'tiles' in entry or bool(entry.get('url')) == bool(entry.get('bundled_path')):raise ValueError('资源需声明唯一来源')
                        if entry.get('url'):self._url(entry['url'],resolve=False)
                        else:
                            if not isinstance(entry['bundled_path'],str) or not entry['bundled_path'].startswith('resources/bundles/'):raise ValueError('内置资源来源无效')
                            safe_path(self.resources,entry['bundled_path'])
                    else:raise ValueError('资源文件类型无效')
                item['size']=sum(f['size'] for f in item['files'])
                item['download_size']=sum(self._source_size(f) for f in item['files'])
                self._packages.append(item)
            if (sum(p['size'] for p in self._packages)>MAX_BYTES
                    or sum(p['download_size'] for p in self._packages)>MAX_BYTES):raise ValueError('资源总大小超限')
            if self._packages:self._catalog_state,self._hint='ready','选择所需资源后准备；完成后请重启软件，程序不会自动开始巡航。'
        except (OSError,ValueError,TypeError,KeyError):
            self._packages=[]
            self._hosts=set()
            self._dns=PublicDNS(())
            self._catalog_state,self._hint='invalid','资源清单校验失败，请使用完整的安装目录。'

    @staticmethod
    def _source_size(entry):
        return sum(tile['size'] for tile in entry['tiles']['files']) if entry.get('kind')=='tile_recipe' else entry['size']

    def _url(self,url,*,resolve=True):
        if not isinstance(url,str):raise ValueError('资源下载地址无效')
        p=urlsplit(url)
        if (any(ord(char)<=32 for char in url) or '\\' in url or p.scheme!='https'
                or p.hostname not in self._hosts or p.username or p.password or p.port not in (None,443) or p.fragment):
            raise ValueError('资源下载地址不在可信清单内')
        if resolve:self._dns.resolve(p.hostname)
        return url

    @staticmethod
    def _matches(path,entry):
        return path.is_file() and path.stat().st_size==entry['size'] and hashlib.sha256(path.read_bytes()).hexdigest()==entry['sha256']

    def _checks(self):
        map_sets=[('assets/map/felis.json','assets/map/felis.png'),('assets/map/sprout_valley.json','assets/map/sprout_valley.png')]
        map_available=any(all(safe_path(self.root,p).is_file() for p in paths) for paths in map_sets)
        groups=[('maps','至少一张地图与配套底图',()),
                ('templates','识别模板',('assets/coco_annotations.json','assets/map/special_kibo_core8_source.png')),
                ('ocr','OCR模型',('local-ocr/det/det.onnx','local-ocr/rec/rec.onnx','local-ocr/ppocrv5_dict.txt'))]
        return [dict(key=key,label=label,available=map_available if key=='maps' else all(safe_path(self.root,p).is_file() for p in paths),detail='仅检查文件存在，实际可用性仍须启动自检。') for key,label,paths in groups]

    @staticmethod
    def _identity(path):
        info=path.stat()
        return (info.st_dev,info.st_ino,info.st_size,info.st_mtime_ns)

    def _known_installed(self,path,entry):
        # 轮询只比较文件身份；完整hash仅由安装工作器核验，避免大图阻塞取消/停止。
        try:return self._verified_files.get(str(path))==(self._identity(path),entry['sha256'])
        except OSError:return False

    def status(self):
        with self._lock:
            packages=[]
            for item in self._packages:
                installed=all(self._known_installed(safe_path(self.root,f['path']),f) for f in item['files'])
                available=all(f.get('kind')=='tile_recipe' or bool(f.get('url')) or safe_path(self.resources,f['bundled_path']).is_file() for f in item['files'])
                packages.append({**{key:item.get(key,'') for key in ('id','label','version','kind','source_url','license_note')},
                    'required':bool(item.get('required')), 'installed':installed,'available':available,'size':item['size'],
                    'reason':'' if available else '安装目录中缺少对应资源，且没有可用下载项。'})
            return dict(readonly=self.readonly,busy=bool(self.is_busy()),catalog_status=self._catalog_state,hint=self._hint,
                status=self._state,error=self._error,packages=packages,progress=deepcopy(self._progress),checks=self._checks())

    def local_package_ids(self):
        """离线入口仅接受全部来自本包的资源，不发起远程请求。"""
        with self._lock:
            if not self._packages or any(entry.get('url') or not entry.get('bundled_path')
                                         for package in self._packages for entry in package['files']):
                raise ValueError('离线准备只接受完整的本地资源包。')
            return [package['id'] for package in self._packages]

    def start(self,package_ids):
        with self._lock:
            if self.readonly:raise PermissionError('当前会话不允许安装运行资源')
            if self.is_busy():raise ValueError('请停止任务后准备资源')
            if self._thread and self._thread.is_alive():raise ValueError('已有资源准备任务')
            if not isinstance(package_ids,list) or not 1<=len(package_ids)<=16 or len(set(package_ids))!=len(package_ids):raise ValueError('资源选择无效')
            selected=[p for p in self._packages if p['id'] in package_ids]
            if len(selected)!=len(package_ids):raise ValueError('选择的资源不在当前清单中')
            # 已有资源完整性由工作器校验，不让大文件hash占用API/取消锁。
            self._state,self._error='running',''
            self._progress=dict(bytes=0,total=sum(p['download_size'] for p in selected),
                packages={p['id']:dict(bytes=0,total=p['download_size'],status='waiting') for p in selected})
            self._cancel.clear()
            self._thread=threading.Thread(target=self._run,args=(selected,),name='resource-setup',daemon=True)
            self._thread.start()
        return self.status()

    def _check_cancel(self):
        if self._cancel.is_set() or self.is_busy():raise InterruptedError('资源准备已取消')

    def _advance(self,package_id,count):
        with self._lock:
            self._progress['bytes']+=count
            self._progress['packages'][package_id]['bytes']+=count

    def _phase(self,package_id,value):
        with self._lock:
            self._progress['phase']=value
            self._progress['packages'][package_id]['phase']=value

    def _copy_source(self,opener,entry,writer,package_id,*,advance=True):
        """文件和瓦片共用URL/DNS/跳转校验及有界读取；不放宽代理策略。"""
        self._check_cancel()
        source=(safe_path(self.resources,entry['bundled_path']).open('rb') if entry.get('bundled_path')
            else opener.open(Request(self._url(entry['url']),headers={'User-Agent':'APAP-resource-setup/1'}),timeout=15))
        count=0;digest=hashlib.sha256()
        with source:
            if entry.get('url'):self._url(source.geturl())
            while True:
                self._check_cancel()
                chunk=source.read(min(128*1024,entry['size']-count+1))
                if not chunk:break
                count+=len(chunk)
                if count>entry['size']:raise ValueError('资源大小超过清单')
                writer.write(chunk);digest.update(chunk)
                if advance:self._advance(package_id,len(chunk))
        if count!=entry['size'] or digest.hexdigest()!=entry['sha256']:raise ValueError('资源大小或SHA256校验不符')
        self._check_cancel()

    def _fetch_tile(self,opener,tile,package_id):
        # 只重试内存缓冲中的网络读取；size/hash/解码、策略及磁盘写入均不在重试范围。
        with self._lock:
            previous=self._progress.get('tile',{})
            index=previous.get('index',0)+1
        for attempt in range(1,4):
            self._check_cancel()
            info=dict(x=tile['x'],y=tile['y'],index=index,attempt=attempt)
            with self._lock:
                self._progress['tile']=info
                self._progress['packages'][package_id]['tile']=dict(info)
            self._phase(package_id,'downloading')
            try:
                with io.BytesIO() as writer:
                    self._copy_source(opener,tile,writer,package_id,advance=False)
                    raw=writer.getvalue()
                self._check_cancel()
                self._advance(package_id,len(raw))
                return raw
            except (OSError,URLError) as exc:
                if isinstance(exc,InterruptedError):raise
                if isinstance(exc,HTTPError):exc.close()
                message=_network_message(exc)
                with self._lock:
                    self._progress['tile']['cause']=message
                    self._progress['packages'][package_id]['tile']['cause']=message
                if not _retry_network(exc) or attempt==3:
                    raise ResourceNetworkError(message) from exc
                self._phase(package_id,'retry_wait')
                if self._cancel.wait(attempt):raise InterruptedError('资源准备已取消')
                self._check_cancel()

    def _run(self,packages):
        stage=None
        installed=[]
        try:
            import uuid
            stage=safe_path(self.root,'resource_setup/staging/'+uuid.uuid4().hex)
            stage.mkdir(parents=True)
            ready=[]
            outer=self
            class Redirects(HTTPRedirectHandler):
                def redirect_request(self,req,fp,code,msg,headers,newurl):
                    outer._url(newurl)
                    return super().redirect_request(req,fp,code,msg,headers,newurl)
            opener=build_opener(ProxyHandler({}),Redirects(),PinnedHTTPSHandler(self._dns,self._url))
            for package in packages:
                with self._lock:self._progress['packages'][package['id']]['status']='running'
                for index,entry in enumerate(package['files']):
                    self._check_cancel()
                    with self._lock:
                        self._progress.update(package_id=package['id'],file=entry['path'])
                        self._progress.pop('tile',None)
                        self._progress['packages'][package['id']].pop('tile',None)
                    destination=safe_path(self.root,entry['path'])
                    if destination.exists():
                        self._phase(package['id'],'verifying')
                        if not self._matches(destination,entry):raise ValueError('已存在不同版本的资源；原文件保持不变，请使用新的数据目录。')
                        self._advance(package['id'],self._source_size(entry))
                        with self._lock:self._verified_files[str(destination)]=(self._identity(destination),entry['sha256'])
                        continue
                    temporary=stage/(package['id']+'-'+str(index))
                    if entry.get('kind')=='tile_recipe':
                        assemble(entry,temporary,fetch_tile=lambda tile:self._fetch_tile(opener,tile,package['id']),
                            check_cancel=self._check_cancel,phase=lambda value:self._phase(package['id'],value))
                    else:
                        self._phase(package['id'],'downloading')
                        with temporary.open('xb') as writer:self._copy_source(opener,entry,writer,package['id'])
                    ready.append((temporary,entry,package['id']))
                with self._lock:self._progress['packages'][package['id']]['status']='verified'
            self._check_cancel()
            for temporary,entry,package_id in ready:
                self._phase(package_id,'installing')
                destination=safe_path(self.root,entry['path'])
                destination.parent.mkdir(parents=True,exist_ok=True)
                self._check_cancel()
                # 同卷原子硬链接仅创建不存在的目标，不暴露半写文件、不覆盖旧资源。
                os.link(temporary,destination)
                identity=self._identity(destination)
                installed.append((destination,entry,identity))
                with self._lock:self._verified_files[str(destination)]=(identity,entry['sha256'])
                self._check_cancel()
            with self._lock:
                self._check_cancel()
                self._state='completed'
                self._progress['phase']='completed'
                for package in packages:self._progress['packages'][package['id']]['phase']='completed'
        except InterruptedError:
            with self._lock:self._state,self._error='idle','准备已取消，可重新开始。'
        except Exception as exc:
            if isinstance(exc,FileExistsError):message='资源目标已存在；原文件保持不变。'
            elif isinstance(exc,ValueError):message=str(exc)
            elif isinstance(exc,(OSError,URLError)):message=_network_message(exc) if self._progress.get('tile') else '资源读取或写入失败（'+type(exc).__name__+'），请检查网络、权限和安装文件。'
            else:message='资源读取或写入失败，请检查网络、权限和安装文件。'
            with self._lock:self._state,self._error='failed',message
        finally:
            if self._state!='completed':
                for destination,entry,identity in reversed(installed):
                    try:
                        safe_path(self.root,entry['path'])
                        if self._identity(destination)==identity:destination.unlink()
                    except (OSError,ValueError):pass
                    with self._lock:self._verified_files.pop(str(destination),None)
            if stage is not None:shutil.rmtree(stage,ignore_errors=True)

    def cancel(self):
        with self._lock:
            if self._thread and self._thread.is_alive():
                self._state='cancelling';self._cancel.set()
        return self.status()

    def close(self,timeout=3.):
        self._cancel.set()
        thread=self._thread
        if thread is not None:thread.join(timeout)
        return thread is None or not thread.is_alive()
