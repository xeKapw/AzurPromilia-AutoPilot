"""Run only against a disposable instance through the loopback SSH forward."""
import io, json, secrets, hashlib, zipfile, requests
base='http://[::1]:19091'
def client():
    s=requests.Session()
    s.trust_env=False
    s.headers['X-APAP-Next']='1'
    return s

def call(s,path,method='GET',code=200,**kw):
    r=s.request(method,base+'/api/'+path,timeout=15,**kw)
    assert r.status_code==code,(path,r.status_code,r.text[:150])
    if code==200:
        return r.json()

a,u,g=client(),client(),client()
assert call(g,'next/health')['ok']
assert not call(g,'next/resources')['items']
assert g.get(base+'/').ok and g.get(base+'/next/').ok
assert g.get(base+'/api/config').ok
for s,name in [(a,'admin'),(u,'writer')]:
    data=dict(username=name,password=secrets.token_hex(14))
    call(s,'auth/register','POST',json=data)
    call(s,'auth/logout','POST',json={})
    call(s,'auth/login','POST',json=data)
    assert call(s,'next/resources')['user']['admin']==(s==a)
print('auth + v92 OK')
call(g,'next/resources','POST',401,json={'title':'x'})
call(u,'next/resources?manage=true',code=403)
call(a,'admin/diagnostics')
call(u,'admin/diagnostics',code=403)
line=dict(name='南岸巡航',mapId='sprout-valley',mapVersion='1',purpose='patrol',farmOptions={'test':1},points=[dict(x=x,y=y,v92Options={'test':1}) for x,y in [(800,860),(815,830),(856,807),(930,800),(962,820)]])
data=dict(title='山谷与城邦',description='测试用双地图线路',routes=[line,dict(line,mapId='felis',name='城邦南门')])
root='next/resources'
rid=call(u,root,'POST',json=data)['id']
path=root+'/'+rid
call(u,path,'PUT',json=data)
call(u,root,'POST',422,json=dict(data,routes=[dict(line,points=[dict(x=-5,y=3)])]))
assert u.post(base+'/api/'+root,json=data,headers={'X-APAP-Next':'0'}).status_code==403
assert call(g,root)['items'][0]['kind']=='folder'
assert 'Options' not in str(call(g,path+'/download'))
for flag in ('like','favorite'):
    call(u,path+'/flags/'+flag+'?active=true','PUT',json={})
call(u,path+'/flags/featured?active=true','PUT',403,json={})
call(a,path+'/flags/featured?active=true','PUT',json={})
call(u,path+'/comments','POST',json=dict(body='试运行'))
item=call(u,root)['items'][0]
assert all(item[k]==1 for k in ['liked','likes','saved','featured','comments','downloads'])
cid=call(a,'next/comments')[0]['id']
call(a,'next/comments/'+cid,'DELETE')
for hidden in ['true','false']:
    call(a,path+'/flags/hidden?active='+hidden,'PUT',json={})
    if hidden=='true':
        call(g,path+'/download',code=404)
        assert not call(g,root)['items']
print('folder, privacy, comment, flags, permissions OK')
for i,name in enumerate(['暮色山麓','微风峡谷','雾林边缘']):
    call(u,root,'POST',json=dict(title=name,routes=[dict(line,name=name,mapId='felis' if i==1 else 'sprout-valley')]))
buf=io.BytesIO()
with zipfile.ZipFile(buf,'w') as z:
    z.writestr('strategy.json',b'{}')
    z.writestr('manifest.json',json.dumps(dict(id='demo',title='测试策略',author='test',version='1.0',minHost='0.1',type='strategy',game='azur-promilia',files={'strategy.json':hashlib.sha256(b'{}').hexdigest()})))
files={'file':('demo.zip',buf.getvalue())}
call(u,'next/packs','POST',403,files=files)
call(a,'next/packs','POST',422,files={'file':('invalid.zip',b'bad')})
pid=call(a,'next/packs','POST',files=files)['id']
assert g.get(base+'/api/next/resources/'+pid+'/download').content==buf.getvalue()
assert g.get(base+'/api/next/resources/'+pid+'/download?inline=true').content==buf.getvalue()
print('ZIP OK')

# One member must satisfy both map and purpose. Include both farm formats and single-line folders.
farm = dict(line, name='城邦据点', purpose='farm_shiny', mapId='felis')
mixed = dict(farm, name='城邦混合线路', purpose='farm_mixed', farmVersion=1,
             points=[dict(p, pointId=str(i)) for i, p in enumerate(line['points'])])
for title, routes, expected in [
        ('山谷和城邦合集', [line, farm, mixed], ['巡航', '刷闪', '刷闪']),
        ('城邦刷闪合集', [mixed] * 25, ['刷闪'] * 25),
        ('单条巡航文件夹', [line], ['巡航'])]:
    rid = call(u, root, 'POST', json=dict(title=title, routes=routes, folder=True))['id']
    item = next(x for x in call(g, root)['items'] if x['id'] == rid)
    assert item['kind'] == 'folder' and [l['type'] for l in item['lines']] == expected
    assert [l['map'] for l in item['lines']] == [r['mapId'] for r in routes]
print('route categories OK')

if call(g, root).get('community'):
    from pathlib import Path
    from community_pack import build, docs
    assert not call(g, root)['canSubmitPlugin'] and call(u, root)['canSubmitPlugin']
    other = client()
    call(other, 'auth/register', 'POST', json=dict(username='other', password=secrets.token_hex(14)))
    assert call(a, root)['canSubmitPlugin']
    prefix = 'next/plugins/'
    assert call(g, prefix + 'catalog') == {'packages': [], 'blocked': []}
    call(g, prefix + 'submissions', code=401)
    assert call(u, prefix + 'submissions')['canSubmit']
    # Use an isolated package identifier with an actual minimum host, not the local-only template.
    import tempfile, shutil
    with tempfile.TemporaryDirectory() as temp:
        folder = Path(temp) / 'check'
        shutil.copytree(docs() / 'reward-check', folder)
        manifest = folder / 'manifest.json'
        body = json.loads(manifest.read_bytes())
        body.update(id='smoke.rewards', minHost='0.1.0')
        manifest.write_text(json.dumps(body), encoding='utf8')
        package = build(folder)
    files = {'file': ('rewards.zip', package)}
    call(g, prefix + 'submit', 'POST', 401, files=files)
    submitted = call(u, prefix + 'submit', 'POST', files=files)
    call(other, prefix + 'submit', 'POST', 403, files=files)
    assert call(other, prefix + 'submissions')['items'] == []
    assert not call(a, prefix + 'submissions?mine=true')['items']
    assert not call(other, prefix + 'submissions?mine=false&q=writer')['items']
    assert call(a, prefix + 'submissions?state=pending&q=writer')['items'][0]['digest'] == submitted['digest']
    assert not call(a, prefix + 'submissions?state=approved')['items']
    assert not call(g, prefix + 'browse')['items']
    save = prefix + 'favorite/smoke.rewards?active=true'
    call(g, save, 'PUT', 401, json={})
    call(other, save, 'PUT', 404, json={})
    mine, = call(u, prefix + 'submissions')['items']
    assert mine['state'] == 'pending' and mine['ownerName']
    assert not call(g, prefix + 'catalog')['packages']
    call(u, prefix + 'inspect/' + submitted['digest'], code=403)
    sha = submitted['digest']
    assert sha == hashlib.sha256(package).hexdigest() and submitted['state'] == 'pending'
    assert call(a, prefix + 'inspect/' + sha)['current']['manifest']['id'] == 'smoke.rewards'
    call(g, prefix + 'download/' + sha, code=404)
    call(u, prefix + 'review/' + sha, 'POST', 403, json={'state': 'approved'})
    call(a, prefix + 'review/' + sha, 'POST', json={'state': 'approved'})
    assert call(g, prefix + 'catalog')['packages'][0]['digest'] == sha
    assert call(u, prefix + 'browse')['items'][0]['mine']
    assert call(other, save, 'PUT', json={})['saved']
    assert call(other, save, 'PUT', json={})['saved']
    assert call(other, prefix + 'browse')['items'][0]['saved']
    assert not call(u, prefix + 'browse')['items'][0]['saved']
    assert not call(g, prefix + 'browse')['items'][0]['saved']
    assert g.get(base + '/api/' + prefix + 'download/' + sha, timeout=15).content == package
    call(a, prefix + 'review/' + sha, 'POST', json={'state': 'withdrawn', 'reason': 'smoke'})
    assert not call(other, prefix + 'browse')['items']
    assert not call(other, save.replace('true', 'false'), 'PUT', json={})['saved']
    assert not call(g, prefix + 'catalog')['packages']
    call(a, prefix + 'review/' + sha, 'POST', json={'state': 'blocked', 'reason': 'smoke'})
    assert call(g, prefix + 'catalog')['blocked'][0]['digest'] == sha
    call(g, prefix + 'download/' + sha, code=404)
    with tempfile.TemporaryDirectory() as temp:
        folder = Path(temp) / 'route'
        shutil.copytree(docs() / 'chest-direct', folder)
        manifest = folder / 'manifest.json'
        body = json.loads(manifest.read_bytes())
        catalog = prefix + 'catalog?schema=2&workspace=chestRoute'
        key = catalog + '&host=0.2.13'
        call(g, catalog + '&host=bad', code=422)
        for version, minimum in [('1.0.9', '0.1.0'), ('1.0.10', '0.2.13')]:
            body.update(id='smoke.route', minHost=minimum, version=version)
            manifest.write_text(json.dumps(body), encoding='utf8')
            package = build(folder)
            sha = call(u, prefix + 'submit', 'POST', files={'file': ('route.zip', package)})['digest']
            old = call(g, key)['packages']
            assert [p['version'] for p in old] == ([] if version == '1.0.9' else ['1.0.9'])
            assert [p['version'] for p in call(other, prefix + 'browse')['items']] == [p['version'] for p in old]
            call(g, prefix + 'download/' + sha, code=404)
            call(u, prefix + 'review/' + sha, 'POST', 403, json={'state': 'approved'})
            call(a, prefix + 'review/' + sha, 'POST', json={'state': 'approved'})
            for query in ('', '?schema=2', '?workspace=chestRoute'):
                assert not call(g, prefix + 'catalog' + query)['packages']
            current, = call(g, key)['packages']
            assert current['minHost'] == minimum
            for query in ('', '&host=0.2.9', '&host=0.2.11'):
                assert not call(g, catalog + query)['packages']
            assert call(g, catalog + '&host=0.2.12')['packages'][0]['version'] == '1.0.9'
            compatible, = call(g, prefix + 'browse?host=0.2.12')['items']
            assert compatible['version'] == '1.0.9' and compatible['minHost'] == '0.2.12' and not compatible['requiresUpdate']
            assert call(g, prefix + 'browse?host=0.2.11')['items'][0]['requiresUpdate']
            assert 'saved' not in current and 'ownerName' not in current and 'submitted' not in current
            if version == '1.0.9':
                call(other, prefix + 'favorite/smoke.route?active=true', 'PUT', json={})
            card, = call(other, prefix + 'browse')['items']
            assert card['saved'] and card['version'] == version and not card['mine']
            assert current['workspace'] == 'chestRoute' and current['version'] == version and current['digest'] == sha
            assert g.get(base + '/api/' + prefix + 'download/' + sha, timeout=15).content == package
        call(a, prefix + 'review/' + sha, 'POST', json={'state': 'blocked', 'reason': 'smoke'})
        assert call(g, key)['packages'][0]['version'] == '1.0.9'
        card, = call(other, prefix + 'browse')['items']
        assert card['saved'] and card['version'] == '1.0.9'
        call(other, prefix + 'favorite/smoke.route?active=false', 'PUT', json={})
        assert not call(other, prefix + 'browse')['items'][0]['saved']
        assert len(call(g, prefix + 'catalog')['blocked']) == 2
        assert call(g, catalog + '&host=0.2.9')['blocked'] == call(g, key)['blocked']
    print('plugin public authors, admin-only review, previous version while pending, submission, approval, download, withdrawal and block OK')
