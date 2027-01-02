import { type Row, type Rule } from './workflowPlan'
import { useWorkspace } from './workspace'
import { t } from './text'

const targets: Record<string,string> = {
  seconds: 'seconds', rounds: 'int', quantity: 'int', high: 'bool', rescan: 'bool', resume: 'bool'
}
const ops: Record<string,string[]> = {
  int: ['eq','gt','lt'], seconds: ['eq','gt','lt'], text: ['eq','contains'], bool: ['eq'], instant: ['after','before']
}
export function Variables({ r, patch }: { r: Row; patch: (changes: Partial<Row>) => void }) {
  const { home, workflowLibrary: { data } } = useWorkspace()
  const resumable = r.kind === 'patrol'
  const rows = data.plans.find(p => p.id === data.selected)?.rows ?? []
  function visible(list: Row[]): Row[] {
    return list.flatMap(s => {
      if (!s.enabled) return [s]
      const other = visible(s.alternate ?? [])
      return other.some(v => v.id === r.id) ? [s,...other] : [s,...visible(s.body),...other]
    })
  }
  const flat = visible(rows)
  const outputs = (item: Row) => home?.plugins.find(p => p.id === (['mail','daily'].includes(item.kind) ? 'rewards' : item.kind))?.outputs ?? []
  const fields = flat.slice(0, Math.max(0, flat.findIndex(item => item.id === r.id))).flatMap((s,i) => !s.enabled ? [] :
    outputs(s).map(f => ({ ...f, source: s.id, label: (i+1) + ' · ' + t('task.'+s.kind) + ' · ' + t('var.'+f.key) })))
  const options = r.kind === 'wait' ? ['seconds'] : [...(r.millUntilEmpty || r.kind === 'worldLevel' || r.kind === 'duel' ? [] : ['rounds']), ...(
    r.kind === 'home' ? ['quantity','high','rescan'] : resumable ? ['resume'] : [])]
  const bindings = r.bindings ?? (r.binding && r.target ? { [r.target]: r.binding } : {})
  const rules = r.rules ?? (r.when ? [r.when] : [])
  const branch = r.kind === 'condition'
  const find = (x?: Rule) => fields.find(f => f.source === x?.source && f.key === x.field)
  function picker(current: Rule | undefined, change: (next?: Rule) => void, target = '') {
    const bind = !!target
    const choices = fields.filter(f => !bind || f.type === targets[target])
    const index = choices.findIndex(f => f === find(current))
    return <select aria-label={t(bind ? 'var.bind' : 'var.when')} value={current ? index : ''} onChange={e => {
      const f = e.target.value === '' ? undefined : choices[Number(e.target.value)]
      const next = f && { source: f.source, field: f.key, op: bind ? 'bind' : 'exists', value: '' }
      change(next)
    }}>
      <option value="">{t(bind ? 'var.fixed' : 'common.delete')}</option>
      {current && index < 0 && <option disabled value="-1">{t('wf.invalidVariable')}</option>}
      {choices.map((f,i) => <option key={i} value={i}>{f.label}</option>)}
    </select>
  }
  function save(next: Rule[]) {
    if (next[0]?.or) next[0] = { ...next[0], or: false }
    patch({ when: undefined, rules: next.length ? next : undefined })
  }
  function condition(rule: Rule, i: number) {
    const type = find(rule)?.type
    const update = (change: Partial<Rule>) => save(rules.map((v,j) => i === j ? { ...v,...change } : v))
    return <div className="wf-rule" key={i}>
      {i === 0 ? t('var.when') : <select aria-label={t('var.order')} value={rule.or ? 'OR' : 'AND'}
        onChange={e => update({ or: e.target.value === 'OR' })}><option>AND</option><option>OR</option></select>}
      {picker(rule, next => next ? update(next) : save(rules.filter((_,j) => i !== j)))}
      {rule && type && <>
        <select aria-label={t('var.when')} value={rule.op} onChange={e => update({ op: e.target.value, value: type === 'bool' ? 'true' : type === 'text' ? '' : '0' })}>
          {['exists', ...ops[type]].map(k => <option key={k} value={k}>{t('var.'+k)}</option>)}
        </select>
        {rule.op !== 'exists' && type !== 'instant' && (type === 'bool'
          ? <select value={rule.value} onChange={e => update({ value: e.target.value })}>
            <option>true</option><option>false</option></select>
          : <input aria-label={t('var.value')} type={type === 'text' ? 'text' : 'number'} value={rule.value}
              onChange={e => update({ value: e.target.value })} />)}
        <label><input type="checkbox" checked={!!rule.otherwise} onChange={() => update({ otherwise: !rule.otherwise })} />{t('var.invert')}</label>
      </>}
      <button onClick={() => save(rules.filter((_,j) => i !== j))}>{t('common.delete')}</button>
    </div>
  }
  return <>
    {!!outputs(r).length && <small>{t('var.outputs')} · {outputs(r).map(f => t('var.' + f.key)).join('、')}</small>}
    {!branch && !r.community && options.map(target => (bindings[target] || fields.some(f => f.type === targets[target])) &&
      <label key={target}>{t('var.'+target)} · {t('var.bind')}{picker(bindings[target], next => {
        const changed = { ...bindings }
        if (next) changed[target] = next
        else delete changed[target]
        patch({ binding: undefined, target: undefined, bindings: Object.keys(changed).length ? changed : undefined })
      },target)}</label>)}
    {rules.map(condition)}
    {fields.length > 0 ? <button disabled={rules.length >= 32} onClick={() => save([...rules,
      { source: fields[0].source, field: fields[0].key, op: 'exists', value: '' }])}>+ {t('var.addRule')}</button>
      : branch && <small>{t('var.noSource')}</small>}
    {rules.length > 1 && <small>{t('var.order')}</small>}
  </>
}
