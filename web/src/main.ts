import { createApp } from 'vue'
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
      component: () => import('./views/TaskBoardView.vue'),
    },
    {
      path: '/tasks/new',
      name: 'task-new',
      component: () => import('./views/TaskCreateView.vue'),
    },
    {
      path: '/tasks/:id/artifacts/:artifactId',
      name: 'artifact',
      component: () => import('./views/ArtifactView.vue'),
    },
    {
      path: '/tasks/:id',
      name: 'task',
      component: () => import('./views/TaskDetailView.vue'),
    },
    { path: '/settings', redirect: '/settings/projects' },
    {
      path: '/settings/projects',
      component: () => import('./views/ProjectsView.vue'),
    },
    {
      path: '/settings/agents',
      component: () => import('./views/AgentsView.vue'),
    },
    {
      path: '/settings/runtime',
      component: () => import('./views/RuntimeView.vue'),
    },
    {
      path: '/:pathMatch(.*)*',
      name: 'not-found',
      component: TaskPlaceholderView,
    },
  ],
})

const app = createApp(App)
app.use(createPinia()).use(router)
app.mount('#app')
