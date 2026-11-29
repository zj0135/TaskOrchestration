import { createApp } from 'vue'
import { createPinia } from 'pinia'
import { createRouter, createWebHistory } from 'vue-router'
import { ElAlert, ElButton, ElTag } from 'element-plus'
import 'element-plus/es/components/alert/style/css'
import 'element-plus/es/components/button/style/css'
import 'element-plus/es/components/tag/style/css'
import App from './App.vue'
import StartupView from './views/StartupView.vue'
import './style.css'

const router = createRouter({
  history: createWebHistory(),
  routes: [
    { path: '/', redirect: '/tasks' },
    { path: '/tasks', component: StartupView },
    { path: '/:pathMatch(.*)*', redirect: '/tasks' },
  ],
})

const app = createApp(App)
app.use(createPinia()).use(router)
app.component('ElAlert', ElAlert).component('ElButton', ElButton).component('ElTag', ElTag)
app.mount('#app')
