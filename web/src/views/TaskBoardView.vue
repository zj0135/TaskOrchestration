<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import type {
  PageResponse,
  ProjectDto,
  RepositoryType,
  TaskBoardDto,
  TaskCardDto,
  TaskStatus,
} from '../api/contracts.generated'
import { api, message } from '../api/client'
import { subscribeBoard } from '../api/signalr'
import { date } from '../composables/forms'
import { boardColumnMeta, taskStatusMeta } from '../composables/tasks'
import RepositoryBadge from '../components/RepositoryBadge.vue'
import StatusBadge from '../components/StatusBadge.vue'
import TaskCard from '../components/TaskCard.vue'
import TaskCreateModal from '../components/TaskCreateModal.vue'
import UiSelect, { type SelectOption } from '../components/UiSelect.vue'

const route = useRoute()
const router = useRouter()

const projects = ref<ProjectDto[]>([])
const search = ref(typeof route.query.search === 'string' ? route.query.search : '')
const projectId = ref(typeof route.query.projectId === 'string' ? route.query.projectId : '')
const repoType = ref<RepositoryType | ''>(
  route.query.repo === 'Git' || route.query.repo === 'Svn' ? route.query.repo : '',
)
const statusFilter = ref<TaskStatus | ''>(
  typeof route.query.status === 'string' && route.query.status in taskStatusMeta
    ? (route.query.status as TaskStatus)
    : '',
)
const viewMode = ref<'board' | 'list'>(
  route.query.view === 'list' ||
    statusFilter.value === 'Failed' ||
    statusFilter.value === 'Cancelled'
    ? 'list'
    : 'board',
)
const page = ref(
  typeof route.query.page === 'string' && Number(route.query.page) > 0
    ? Number(route.query.page)
    : 1,
)

const board = ref<TaskBoardDto | null>(null)
const list = ref<PageResponse<TaskCardDto> | null>(null)
const columnLimits = ref<Record<string, number>>({})
const loading = ref(true)
const error = ref('')
const liveConnected = ref(false)
const showCreateModal = ref(route.query.new === '1')
let unsubscribe: (() => void) | null = null
let fetchSeq = 0

function openCreateModal() {
  showCreateModal.value = true
}

function closeCreateModal() {
  showCreateModal.value = false
  if (route.query.new) {
    const rest = { ...route.query }
    delete rest.new
    void router.replace({ query: rest })
  }
}

function onTaskCreated() {
  void fetchData()
}

const statusOptions = Object.keys(taskStatusMeta) as TaskStatus[]

const projectSelectOptions = computed<SelectOption[]>(() => [
  { value: '', label: '全部项目', meta: `${projects.value.length} 个仓库` },
  ...projects.value.map((p) => ({
    value: p.id,
    label: p.name,
    badge: p.repositoryType === 'Git' ? 'GIT' : 'SVN',
    tone: (p.repositoryType === 'Git' ? 'warning' : 'info') as SelectOption['tone'],
  })),
])

const statusSelectOptions = computed<SelectOption[]>(() => [
  { value: '', label: '全部状态' },
  ...statusOptions.map((s) => ({
    value: s,
    label: taskStatusMeta[s].label,
    tone: taskStatusMeta[s].tone,
  })),
])

const totalPages = computed(() =>
  list.value ? Math.max(1, Math.ceil(list.value.totalCount / list.value.pageSize)) : 1,
)

const boardStats = computed(() => {
  const cols = board.value?.columns ?? []
  const countOf = (name: string) =>
    cols.find((c) => c.column === name)?.totalCount ?? 0
  const total = cols.reduce((acc, c) => acc + c.totalCount, 0)
  return {
    total,
    running: countOf('Running'),
    waiting: countOf('WaitingInput'),
    ready: countOf('Ready'),
    completed: countOf('Completed'),
  }
})

function buildQuery(extraLimit?: number) {
  const params = new URLSearchParams()
  if (search.value.trim()) params.set('search', search.value.trim())
  if (projectId.value) params.set('projectId', projectId.value)
  if (repoType.value) params.set('repositoryType', repoType.value)
  if (statusFilter.value) params.set('status', statusFilter.value)
  if (extraLimit) params.set('limit', String(extraLimit))
  return params
}

function syncUrl() {
  const query: Record<string, string> = {}
  if (search.value.trim()) query.search = search.value.trim()
  if (projectId.value) query.projectId = projectId.value
  if (repoType.value) query.repo = repoType.value
  if (statusFilter.value) query.status = statusFilter.value
  if (viewMode.value === 'list') query.view = 'list'
  if (viewMode.value === 'list' && page.value > 1) query.page = String(page.value)
  void router.replace({ query })
}

async function fetchData() {
  const seq = ++fetchSeq
  loading.value = true
  try {
    if (viewMode.value === 'board') {
      const maxColLimit = Math.max(50, ...Object.values(columnLimits.value))
      const params = buildQuery(maxColLimit)
      const data = await api<TaskBoardDto>(`/tasks/board?${params.toString()}`)
      if (seq === fetchSeq) {
        board.value = data
        error.value = ''
      }
    } else {
      const params = buildQuery()
      params.set('page', String(page.value))
      params.set('pageSize', '20')
      const data = await api<PageResponse<TaskCardDto>>(`/tasks?${params.toString()}`)
      if (seq === fetchSeq) {
        list.value = data
        error.value = ''
      }
    }
  } catch (e) {
    if (seq === fetchSeq) error.value = message(e)
  } finally {
    if (seq === fetchSeq) loading.value = false
  }
}

watch(statusFilter, (val) => {
  if (val === 'Failed' || val === 'Cancelled') viewMode.value = 'list'
  page.value = 1
})

let searchDebounce: ReturnType<typeof setTimeout>
watch([search, projectId, repoType, statusFilter, viewMode, page], () => {
  syncUrl()
  clearTimeout(searchDebounce)
  searchDebounce = setTimeout(() => void fetchData(), 150)
})

function showAnomalies(target: TaskStatus) {
  statusFilter.value = target
  viewMode.value = 'list'
  page.value = 1
}

function resetFilters() {
  search.value = ''
  projectId.value = ''
  repoType.value = ''
  statusFilter.value = ''
  viewMode.value = 'board'
  page.value = 1
}

function loadMoreColumn(col: string, currentLen: number) {
  columnLimits.value = { ...columnLimits.value, [col]: currentLen + 30 }
  void fetchData()
}

onMounted(async () => {
  try {
    projects.value = await api<ProjectDto[]>('/projects')
  } catch {
    // Non-fatal: board can still render without project filter options.
  }
  await fetchData()
  unsubscribe = await subscribeBoard({
    onUpdated: () => void fetchData(),
    onReconnected: () => void fetchData(),
    onStateChange: (connected) => {
      liveConnected.value = connected
    },
  })
})

onUnmounted(() => {
  clearTimeout(searchDebounce)
  unsubscribe?.()
})
</script>

<template>
  <section class="page-hero">
    <div class="page-hero-copy">
      <h1 class="hero-title">任务看板</h1>
    </div>
    <div class="heading-actions">
      <StatusBadge :tone="liveConnected ? 'success' : 'neutral'">
        {{ liveConnected ? '实时同步已连接' : '手动/重连刷新' }}
      </StatusBadge>
      <button type="button" class="primary" @click="openCreateModal">
        ＋ 发布任务
      </button>
    </div>
  </section>

  <section v-if="board" class="telemetry-strip">
    <div v-spotlight class="telemetry-tile spotlight">
      <span class="telemetry-label">在途总数</span>
      <strong class="telemetry-value">{{ boardStats.total }}</strong>
    </div>
    <div v-spotlight class="telemetry-tile spotlight accent-info">
      <span class="telemetry-label">执行中</span>
      <strong class="telemetry-value">{{ boardStats.running }}</strong>
    </div>
    <div
      v-spotlight
      class="telemetry-tile spotlight"
      :class="{ 'accent-warning': boardStats.waiting > 0 }"
    >
      <span class="telemetry-label">等待输入</span>
      <strong class="telemetry-value">{{ boardStats.waiting }}</strong>
    </div>
    <div v-spotlight class="telemetry-tile spotlight accent-success">
      <span class="telemetry-label">待交付 / 已完成</span>
      <strong class="telemetry-value">
        {{ boardStats.ready }} <span class="telemetry-sep">/</span> {{ boardStats.completed }}
      </strong>
    </div>
  </section>

  <div v-spotlight class="toolbar card spotlight">
    <div class="toolbar-search-wrap">
      <svg class="toolbar-search-icon" width="15" height="15" viewBox="0 0 16 16" fill="none" aria-hidden="true">
        <circle cx="7" cy="7" r="4.8" stroke="currentColor" stroke-width="1.5" />
        <path d="M10.7 10.7L13.8 13.8" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" />
      </svg>
      <input
        v-model="search"
        type="search"
        class="toolbar-search"
        placeholder="搜索任务编号或标题…"
        aria-label="搜索任务"
      />
    </div>

    <div class="toolbar-select">
      <UiSelect
        v-model="projectId"
        :options="projectSelectOptions"
        aria-label="按项目筛选"
        compact
      />
    </div>

    <div class="segmented" role="group" aria-label="仓库类型筛选">
      <button
        type="button"
        :class="{ active: repoType === '' }"
        @click="repoType = ''"
      >
        全部
      </button>
      <button
        type="button"
        :class="{ active: repoType === 'Git' }"
        @click="repoType = 'Git'"
      >
        Git
      </button>
      <button
        type="button"
        :class="{ active: repoType === 'Svn' }"
        @click="repoType = 'Svn'"
      >
        SVN
      </button>
    </div>

    <div class="toolbar-select">
      <UiSelect
        v-model="statusFilter"
        :options="statusSelectOptions"
        aria-label="按状态筛选"
        compact
      />
    </div>

    <button type="button" class="secondary" @click="fetchData">刷新</button>

    <button
      v-if="search || projectId || repoType || statusFilter"
      type="button"
      class="text-button"
      @click="resetFilters"
    >
      清除筛选
    </button>

    <div
      v-if="board && (board.failedCount > 0 || board.cancelledCount > 0)"
      class="anomaly-entry"
    >
      <button
        v-if="board.failedCount > 0"
        type="button"
        class="secondary danger-text"
        @click="showAnomalies('Failed')"
      >
        失败 {{ board.failedCount }}
      </button>
      <button
        v-if="board.cancelledCount > 0"
        type="button"
        class="secondary"
        @click="showAnomalies('Cancelled')"
      >
        已取消 {{ board.cancelledCount }}
      </button>
    </div>

    <div class="segmented view-switch" role="group" aria-label="视图切换">
      <button
        type="button"
        :class="{ active: viewMode === 'board' }"
        @click="viewMode = 'board'"
      >
        看板
      </button>
      <button
        type="button"
        :class="{ active: viewMode === 'list' }"
        @click="viewMode = 'list'"
      >
        列表
      </button>
    </div>
  </div>

  <div v-if="error" class="alert error" role="alert">
    <span>{{ error }}</span>
    <button type="button" class="text-button" @click="fetchData">重试</button>
  </div>

  <div v-if="loading && !board && !list" class="card empty-state">
    <span class="loader-ring" aria-hidden="true" />
    <span>正在同步任务管线…</span>
  </div>

  <div v-else-if="viewMode === 'board' && board" class="board-scroll">
    <div class="board-grid">
      <section
        v-for="(col, colIndex) in board.columns"
        :key="col.column"
        class="board-column"
        :class="`col-tone-${boardColumnMeta[col.column].tone}`"
      >
        <div class="board-column-bar" aria-hidden="true" />
        <header class="board-column-header">
          <div class="board-column-title">
            <span class="col-index mono">0{{ colIndex + 1 }}</span>
            <strong>{{ boardColumnMeta[col.column].label }}</strong>
          </div>
          <span class="count mono">{{ col.totalCount }}</span>
        </header>
        <TransitionGroup name="list-kinetic" tag="div" class="board-column-body">
          <p v-if="!col.items.length" key="empty" class="small muted column-empty">
            暂无任务
          </p>
          <TaskCard v-for="card in col.items" :key="card.id" :card="card" />
          <button
            v-if="col.items.length < col.totalCount"
            key="more"
            type="button"
            class="secondary column-more"
            @click="loadMoreColumn(col.column, col.items.length)"
          >
            加载更多（剩余 {{ col.totalCount - col.items.length }}）
          </button>
        </TransitionGroup>
      </section>
    </div>
  </div>

  <section v-else-if="list" v-spotlight class="card spotlight">
    <div v-if="!list.items.length" class="empty-state">
      <div class="empty-symbol">◈</div>
      <p>没有符合当前筛选条件的任务。</p>
      <button type="button" class="primary" @click="openCreateModal">
        ＋ 发布新任务
      </button>
    </div>
    <div v-else class="table-wrap">
      <table class="task-table">
        <thead>
          <tr>
            <th>任务号</th>
            <th>标题</th>
            <th>项目</th>
            <th>仓库与分支</th>
            <th>状态</th>
            <th>执行 Agent</th>
            <th>最新进展</th>
            <th>更新时间</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="item in list.items" :key="item.id">
            <td class="mono">
              <RouterLink :to="`/tasks/${item.id}`" class="table-id-link">
                {{ item.displayNumber }}
              </RouterLink>
            </td>
            <td>
              <RouterLink :to="`/tasks/${item.id}`" class="table-title-link">
                {{ item.title }}
              </RouterLink>
            </td>
            <td>{{ item.projectName }}</td>
            <td>
              <div class="table-repo-cell">
                <RepositoryBadge :type="item.repositoryType" />
                <span class="mono small">{{ item.sourceBranch.displayName }}</span>
              </div>
            </td>
            <td>
              <div class="table-status-cell">
                <StatusBadge :tone="taskStatusMeta[item.status].tone">
                  {{ taskStatusMeta[item.status].label }}
                </StatusBadge>
                <StatusBadge v-if="item.cancelRequested" tone="warning">
                  正在取消
                </StatusBadge>
              </div>
            </td>
            <td>{{ item.selectedAgentName || '—' }}</td>
            <td class="small muted">
              {{ item.waitingReason || item.latestProgress || item.displayStage }}
            </td>
            <td class="small muted mono">{{ date(item.updatedAtUtc) }}</td>
          </tr>
        </tbody>
      </table>
    </div>
    <div v-if="list.totalCount > list.pageSize" class="pagination">
      <span class="small muted">
        共 {{ list.totalCount }} 条 · 第 {{ list.page }} / {{ totalPages }} 页
      </span>
      <button
        type="button"
        class="secondary"
        :disabled="page <= 1"
        @click="page--"
      >
        上一页
      </button>
      <button
        type="button"
        class="secondary"
        :disabled="page >= totalPages"
        @click="page++"
      >
        下一页
      </button>
    </div>
  </section>

  <TaskCreateModal
    :open="showCreateModal"
    @close="closeCreateModal"
    @created="onTaskCreated"
  />
</template>
