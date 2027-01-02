import { createRoot } from 'react-dom/client'
import { App } from './App'
import './theme.css'
import './shell.css'
import './finish.css'
import './skins.css'
import './flyouts.css'
import './pluginScreen.css'
import { installHints } from './hints'

installHints()
createRoot(document.getElementById('root')!).render(<App />)
