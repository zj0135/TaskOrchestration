import './lib/uuid'
import { createApp, type Directive } from 'vue'
import { createPinia } from 'pinia'
import { createRouter, createWebHistory } from 'vue-router'
import App from './App.vue'
import TaskPlaceholderView from './views/TaskPlaceholderView.vue'
import './style.css'

const router = createRouter({
  history: createWebHistory(),
  routes: [
    { path: '/', redirect: '/tasks' },
    {
      path: '/tasks',
      name: 'tasks',
      meta: { section: 'tasks', label: '任务看板' },
      component: () => import('./views/TaskBoardView.vue'),
    },
    {
      path: '/tasks/new',
      redirect: '/tasks?new=1',
    },
    {
      path: '/tasks/:id/artifacts/:artifactId',
      name: 'artifact',
      meta: { section: 'tasks', label: '成果与交付' },
      component: () => import('./views/ArtifactView.vue'),
    },
    {
      path: '/tasks/:id',
      name: 'task',
      meta: { section: 'tasks', label: '任务详情' },
      component: () => import('./views/TaskDetailView.vue'),
    },
    { path: '/settings', redirect: '/settings/projects' },
    {
      path: '/settings/projects',
      name: 'settings-projects',
      meta: { section: 'settings', label: '项目配置' },
      component: () => import('./views/ProjectsView.vue'),
    },
    {
      path: '/settings/agents',
      name: 'settings-agents',
      meta: { section: 'settings', label: 'Agent 配置' },
      component: () => import('./views/AgentsView.vue'),
    },
    {
      path: '/settings/runtime',
      name: 'settings-runtime',
      meta: { section: 'settings', label: '运行设置' },
      component: () => import('./views/RuntimeView.vue'),
    },
    {
      path: '/:pathMatch(.*)*',
      name: 'not-found',
      meta: { section: 'tasks', label: '未知路径' },
      component: TaskPlaceholderView,
    },
  ],
})

const spotlightDirective: Directive<HTMLElement> = {
  mounted(el) {
    const onMove = (e: PointerEvent) => {
      const rect = el.getBoundingClientRect()
      el.style.setProperty('--mx', `${e.clientX - rect.left}px`)
      el.style.setProperty('--my', `${e.clientY - rect.top}px`)
    }
    el.addEventListener('pointermove', onMove, { passive: true })
    ;(el as HTMLElement & { __spotlightCleanup?: () => void }).__spotlightCleanup = () => {
      el.removeEventListener('pointermove', onMove)
    }
  },
  unmounted(el) {
    ;(el as HTMLElement & { __spotlightCleanup?: () => void }).__spotlightCleanup?.()
  },
}

const app = createApp(App)
app.directive('spotlight', spotlightDirective)
app.use(createPinia()).use(router)
app.mount('#app')
