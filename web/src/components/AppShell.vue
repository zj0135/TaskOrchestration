<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { useRoute } from 'vue-router'
import { useRuntime } from '../stores/runtime'
import { poll } from '../composables/forms'

const route = useRoute()
const runtime = useRuntime()
const collapsed = ref(false)
const clock = ref('')

const isSettings = computed(() => route.path.startsWith('/settings'))
const routeLabel = computed(() => (route.meta.label as string) || '任务看板')

function updateClock() {
  const now = new Date()
  clock.value = now.toLocaleTimeString('zh-CN', {
    hour12: false,
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
  })
}

let clockTimer: ReturnType<typeof setInterval>
onMounted(() => {
  updateClock()
  clockTimer = setInterval(updateClock, 1000)
})
onUnmounted(() => clearInterval(clockTimer))

poll(runtime.refresh)
</script>

<template>
  <div class="app-shell" :class="{ collapsed }">
    <aside class="sidebar">
      <div class="sidebar-top">
        <RouterLink to="/tasks" class="brand">
          <span class="brand-symbol" aria-hidden="true">
            <svg width="18" height="18" viewBox="0 0 24 24" fill="none">
              <path
                d="M4 6.5H20M12 6.5V19.5M7 13H17"
                stroke="currentColor"
                stroke-width="2.2"
                stroke-linecap="round"
              />
            </svg>
          </span>
          <span class="brand-copy">
            <span class="brand-text">TaskOrchestration</span>
          </span>
        </RouterLink>
      </div>

      <nav class="main-nav" aria-label="主导航">
        <RouterLink
          to="/tasks"
          class="nav-item"
          :class="{ active: !isSettings }"
        >
          <span class="nav-icon" aria-hidden="true">
            <svg width="18" height="18" viewBox="0 0 24 24" fill="none">
              <rect x="3.5" y="4" width="7" height="16" rx="1.8" stroke="currentColor" stroke-width="1.7" />
              <rect x="13.5" y="4" width="7" height="9" rx="1.8" stroke="currentColor" stroke-width="1.7" />
              <rect x="13.5" y="15.5" width="7" height="4.5" rx="1.4" stroke="currentColor" stroke-width="1.7" />
            </svg>
          </span>
          <span class="nav-text">任务看板</span>
          <span class="nav-index mono">01</span>
        </RouterLink>

        <RouterLink
          to="/settings/projects"
          class="nav-item"
          :class="{ active: isSettings }"
        >
          <span class="nav-icon" aria-hidden="true">
            <svg width="18" height="18" viewBox="0 0 24 24" fill="none">
              <circle cx="12" cy="12" r="3.2" stroke="currentColor" stroke-width="1.7" />
              <path
                d="M12 3.5V5.6M12 18.4V20.5M3.5 12H5.6M18.4 12H20.5M5.99 5.99L7.48 7.48M16.52 16.52L18.01 18.01M18.01 5.99L16.52 7.48M7.48 16.52L5.99 18.01"
                stroke="currentColor"
                stroke-width="1.7"
                stroke-linecap="round"
              />
            </svg>
          </span>
          <span class="nav-text">系统配置</span>
          <span class="nav-index mono">02</span>
        </RouterLink>
      </nav>

      <div class="sidebar-footer">
        <RouterLink to="/settings/runtime" class="runner-telemetry">
          <span
            class="runner-orb"
            :class="{
              online: runtime.status?.runnerOnline,
              active: (runtime.status?.activeWorkCount ?? 0) > 0,
            }"
          />
          <span class="runner-telemetry-copy">
            <span class="runner-telemetry-title">
              {{
                runtime.status
                  ? runtime.status.runnerOnline
                    ? 'Runner 在线'
                    : 'Runner 离线'
                  : '探测中…'
              }}
            </span>
            <span class="runner-telemetry-meta">
              {{
                runtime.status
                  ? `活动 ${runtime.status.activeWorkCount} · 排队 ${runtime.status.queuedWorkCount}`
                  : '等待同步'
              }}
            </span>
          </span>
        </RouterLink>
      </div>
    </aside>

    <div class="app-content">
      <header class="topbar">
        <button
          type="button"
          class="icon-button sidebar-toggle"
          aria-label="收起或展开侧栏"
          @click="collapsed = !collapsed"
        >
          <svg width="18" height="18" viewBox="0 0 18 18" fill="none">
            <path
              d="M3 4.5H15M3 9H15M3 13.5H10.5"
              stroke="currentColor"
              stroke-width="1.6"
              stroke-linecap="round"
            />
          </svg>
        </button>

        <div class="topbar-breadcrumb">
          <RouterLink v-if="isSettings" to="/settings/projects" class="breadcrumb-link">
            系统配置
          </RouterLink>
          <RouterLink v-else to="/tasks" class="breadcrumb-link">
            工作空间
          </RouterLink>
          <span class="breadcrumb-slash">/</span>
          <span class="breadcrumb-current">{{ routeLabel }}</span>
        </div>

        <div class="topbar-right">
          <span class="topbar-pill">
            <span
              class="pulse-dot"
              :class="runtime.status?.runnerOnline ? 'online' : 'offline'"
            />
            {{ runtime.status?.runnerOnline ? 'Runner 在线' : 'Runner 离线' }}
          </span>
          <span class="topbar-clock mono">{{ clock }}</span>
        </div>
      </header>

      <main class="main-stage">
        <RouterView v-slot="{ Component, route: viewRoute }">
          <Transition name="page-kinetic" mode="out-in">
            <div :key="viewRoute.path" class="page-frame">
              <component :is="Component" />
            </div>
          </Transition>
        </RouterView>
      </main>
    </div>
  </div>
</template>
