<script setup lang="ts">
import { computed, ref } from 'vue'
import { useRoute } from 'vue-router'
import { useRuntime } from '../stores/runtime'
import { poll } from '../composables/forms'
import StatusBadge from './StatusBadge.vue'
const route = useRoute(),
  runtime = useRuntime(),
  collapsed = ref(false)
const settings = computed(() => route.path.startsWith('/settings'))
poll(runtime.refresh)
</script>
<template>
  <div class="app-shell" :class="{ collapsed }">
    <aside class="sidebar">
      <RouterLink to="/tasks" class="brand"
        ><span class="brand-symbol">T</span
        ><span class="brand-text">TaskOrchestration</span></RouterLink
      >
      <nav class="main-nav" aria-label="主导航">
        <RouterLink to="/tasks" :class="{ active: !settings }"
          ><span aria-hidden="true">▦</span
          ><span class="nav-text">任务看板</span></RouterLink
        >
        <RouterLink to="/settings/projects" :class="{ active: settings }"
          ><span aria-hidden="true">⚙</span
          ><span class="nav-text">系统配置</span></RouterLink
        >
      </nav>
      <div class="sidebar-footer">
        <StatusBadge
          :tone="runtime.status?.runnerOnline ? 'success' : 'neutral'"
          >●</StatusBadge
        ><span class="nav-text"
          >Runner
          {{
            runtime.status
              ? runtime.status.runnerOnline
                ? '在线'
                : '离线'
              : '状态未知'
          }}</span
        >
      </div>
    </aside>
    <div class="app-content">
      <header class="topbar">
        <button
          class="icon-button"
          aria-label="收起或展开侧栏"
          @click="collapsed = !collapsed"
        >
          ☰</button
        ><span
          >工作空间 <span class="breadcrumb-slash">/</span>
          {{ settings ? '系统配置' : '任务看板' }}</span
        ><span class="shared-note">团队共享工作空间</span>
      </header>
      <main><RouterView /></main>
    </div>
  </div>
</template>
