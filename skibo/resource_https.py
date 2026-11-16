"""资源专用公网解析与固定IP HTTPS：不信任代理fake-IP，不二次DNS。"""
from __future__ import annotations

from collections import OrderedDict
import http.client
import ipaddress
import json
import re
import socket
import ssl
import threading
import time
from urllib.parse import urlencode, urlsplit
from urllib.request import HTTPSHandler

FAKE_NETWORK = ipaddress.ip_network('198.18.0.0/15')
DOH_DOWNLOAD_HOSTS = frozenset({'ap-tiles.csxylic.com'})
DOH_HOST, DOH_IP = 'dns.google', '8.8.8.8'
MAX_DNS_BYTES = 64 * 1024
MAX_RECORDS = 32
MAX_CACHE_HOSTS = 16
MAX_CACHE_TTL = 300
SYSTEM_CACHE_TTL = 30


def _hostname(value):
    if not isinstance(value, str):
        raise ValueError('资源DNS域名无效')
    value = value.rstrip('.').lower()
    if (not 1 <= len(value) <= 253 or any(not re.fullmatch(r'[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?', label)
                                         for label in value.split('.'))):
        raise ValueError('资源DNS域名无效')
    return value


def _is_public(address):
    return (address.is_global and not address.is_multicast and not address.is_reserved
            and getattr(address, 'ipv4_mapped', None) is None)


def _public_ip(value):
    if not isinstance(value, str):
        raise ValueError('资源DNS地址无效')
    try:
        address = ipaddress.ip_address(value)
    except ValueError as exc:
        raise ValueError('资源DNS地址无效') from exc
    if not _is_public(address):
        raise ValueError('资源地址不能指向本机或内网')
    return address


def _connect_public(addresses, timeout, source_address=None):
    """直接创建对应地址族的socket；不能让create_connection再次查询域名。"""
    if source_address is not None:
        raise ValueError('资源连接不允许自定义本机绑定')
    addresses = tuple(_public_ip(value) for value in addresses)
    if not addresses:
        raise ValueError('资源DNS无公网地址')
    last_error = None
    for address in addresses:
        connection = socket.socket(socket.AF_INET if address.version == 4 else socket.AF_INET6, socket.SOCK_STREAM)
        try:
            connection.settimeout(timeout)
            target = (str(address), 443) if address.version == 4 else (str(address), 443, 0, 0)
            connection.connect(target)
            return connection
        except OSError as exc:
            connection.close()
            last_error = exc
    raise last_error


class PinnedHTTPSConnection(http.client.HTTPSConnection):
    """TCP固定已验证公网IP，TLS仍以原域名执行SNI及证书校验。"""
    def __init__(self, host, *, addresses, **kwargs):
        super().__init__(host, **kwargs)
        if self.port != 443:
            raise ValueError('资源HTTPS仅允许443端口')
        if not self._context.check_hostname or self._context.verify_mode != ssl.CERT_REQUIRED:
            raise ValueError('资源HTTPS必须验证域名与证书')
        pinned = tuple(str(_public_ip(value)) for value in addresses)
        def connect(address, timeout, source_address=None):
            if address != (self.host, 443) or self._tunnel_host:
                raise ValueError('资源HTTPS不允许代理或连接目标变更')
            return _connect_public(pinned, timeout, source_address)
        self._create_connection = connect

    def set_tunnel(self, *args, **kwargs):
        raise ValueError('资源HTTPS不允许代理隧道')

    def connect(self):
        try:
            super().connect()
        except BaseException:
            self.close()
            raise


def _doh_query(host):
    """固定DoH入口、固定公网IP、固定TLS域名；不跟随跳转、不读环境代理。"""
    connection = PinnedHTTPSConnection(DOH_HOST, addresses=(DOH_IP,), timeout=10)
    try:
        connection.request('GET', '/resolve?' + urlencode({'name': host, 'type': 'A'}),
                           headers={'Accept': 'application/dns-json', 'Connection': 'close'})
        response = connection.getresponse()
        if response.status != 200 or response.headers.get_content_type() not in ('application/dns-json', 'application/json'):
            raise ValueError('固定公网DNS服务响应无效')
        raw = response.read(MAX_DNS_BYTES + 1)
        if len(raw) > MAX_DNS_BYTES:
            raise ValueError('公网DNS响应超限')
        return raw
    finally:
        connection.close()


def _doh_records(raw, host):
    if not isinstance(raw, bytes) or len(raw) > MAX_DNS_BYTES:
        raise ValueError('公网DNS响应超限或格式无效')
    try:
        data = json.loads(raw)
        if (not isinstance(data, dict) or type(data.get('Status')) is not int or data['Status'] != 0
                or data.get('TC') is not False):
            raise ValueError('公网DNS查询失败或响应截断')
        question = data.get('Question')
        if (not isinstance(question, list) or len(question) != 1 or not isinstance(question[0], dict)
                or question[0].get('type') != 1 or _hostname(question[0].get('name')) != host):
            raise ValueError('公网DNS问题与请求不符')
        answers = data.get('Answer')
        if not isinstance(answers, list) or not 1 <= len(answers) <= MAX_RECORDS:
            raise ValueError('公网DNS答案为空或超限')
        aliases, records, names, ttls = {}, [], set(), []
        for row in answers:
            if not isinstance(row, dict) or type(row.get('TTL')) is not int or not 0 <= row['TTL'] <= 2147483647:
                raise ValueError('公网DNS TTL无效')
            name = _hostname(row.get('name'))
            names.add(name)
            ttls.append(row['TTL'])
            if type(row.get('type')) is not int:
                raise ValueError('公网DNS记录类型无效')
            if row['type'] == 5:
                if name in aliases:
                    raise ValueError('公网DNS别名重复')
                aliases[name] = _hostname(row.get('data'))
            elif row['type'] == 1:
                address = _public_ip(row.get('data'))
                if address.version != 4:
                    raise ValueError('公网DNS A记录地址族不符')
                records.append((name, str(address)))
            else:
                raise ValueError('公网DNS含非预期记录')
        chain, current = set(), host
        while True:
            if current in chain:
                raise ValueError('公网DNS别名循环')
            chain.add(current)
            if current not in aliases:
                break
            current = aliases[current]
        if not names.issubset(chain) or not records or any(name != current for name, _ in records):
            raise ValueError('公网DNS答案与域名不符')
        return tuple(dict.fromkeys(address for _, address in records)), min(min(ttls), MAX_CACHE_TTL)
    except (TypeError, KeyError, UnicodeError, json.JSONDecodeError) as exc:
        raise ValueError('公网DNS JSON格式无效') from exc


class PublicDNS:
    def __init__(self, hosts):
        self.hosts = frozenset(_hostname(host) for host in hosts)
        self._cache = OrderedDict()
        self._lock = threading.Lock()

    def resolve(self, host):
        host = _hostname(host)
        if host not in self.hosts:
            raise ValueError('资源DNS域名不在可信清单内')
        with self._lock:
            now = time.monotonic()
            cached = self._cache.get(host)
            if cached is not None and cached[0] > now:
                self._cache.move_to_end(host)
                return cached[1]
            self._cache.pop(host, None)
            rows = socket.getaddrinfo(host, 443, type=socket.SOCK_STREAM)
            if not rows or len(rows) > 64:
                raise ValueError('资源DNS无地址或结果超限')
            addresses = []
            try:
                for row in rows:
                    address = ipaddress.ip_address(row[4][0])
                    if row[0] not in (socket.AF_INET, socket.AF_INET6) or row[4][1] != 443:
                        raise ValueError('资源DNS地址族或端口无效')
                    if (row[0] == socket.AF_INET) != (address.version == 4):
                        raise ValueError('资源DNS地址族不符')
                    addresses.append(address)
            except (IndexError, TypeError) as exc:
                raise ValueError('资源DNS响应格式无效') from exc
            if all(_is_public(address) for address in addresses):
                result, ttl = tuple(dict.fromkeys(str(address) for address in addresses)), SYSTEM_CACHE_TTL
            elif all(address.version == 4 and address in FAKE_NETWORK for address in addresses):
                if host not in DOH_DOWNLOAD_HOSTS:
                    raise ValueError('此资源域名不允许公网DNS回退')
                result, ttl = _doh_records(_doh_query(host), host)
            else:
                raise ValueError('资源地址不能指向本机或内网；混合fake-IP结果亦拒绝')
            if ttl:
                self._cache[host] = (time.monotonic() + ttl, result)
                while len(self._cache) > MAX_CACHE_HOSTS:
                    self._cache.popitem(last=False)
            return result


class PinnedHTTPSHandler(HTTPSHandler):
    def __init__(self, resolver, validate_url):
        super().__init__()
        self.resolver, self.validate_url = resolver, validate_url

    def https_open(self, req):
        self.validate_url(req.full_url)
        if req.has_proxy() or req._tunnel_host:
            raise ValueError('资源HTTPS不允许代理')
        expected = urlsplit(req.full_url).hostname
        def connection(host, **kwargs):
            parsed = urlsplit('https://' + host)
            if parsed.hostname != expected or parsed.port not in (None, 443):
                raise ValueError('资源HTTPS主机与请求不符')
            return PinnedHTTPSConnection(host, addresses=self.resolver.resolve(expected), **kwargs)
        return self.do_open(connection, req, context=self._context)
