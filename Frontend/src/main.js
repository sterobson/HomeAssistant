import { createApp } from 'vue'
import App from './App.vue'
import router from './router.js'
import { vTip } from './directives/tip.js'

createApp(App).use(router).directive('tip', vTip).mount('#app')
