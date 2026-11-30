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
let unsubscribe: (() => void) | null = null
let fetchSeq = 0

const statusOptions = Object.keys(taskStatusMeta) as TaskStatus[]
const totalPages = computed(() =>
  list.value ? Math.max(1, Math.ceil(list.value.totalCount / list.value.pageSize)) : 1,
)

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
  <div class="page-heading">
    <div>
      <h1>任务看板</h1>
      <p>查看所有项目的任务进展</p>
    </div>
    <div class="heading-actions">
      <StatusBadge :tone="liveConnected ? 'success' : 'neutral'">
        {{ liveConnected ? '实时同步已连接' : '手动/重连刷新' }}
      </StatusBadge>
      <RouterLink to="/tasks/new" class="primary button-link"
        >＋ 发布任务</RouterLink
      >
    </div>
  </div>

  <div class="toolbar card">
    <input
      v-model="search"
      type="search"
      class="toolbar-search"
      placeholder="搜索任务编号或标题…"
      aria-label="搜索任务"
    />
    <select v-model="projectId" aria-label="按项目筛选">
      <option value="">全部项目</option>
      <option v-for="p in projects" :key="p.id" :value="p.id">
        {{ p.name }}
      </option>
    </select>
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
    <select v-model="statusFilter" aria-label="按状态筛选">
      <option value="">全部状态</option>
      <option v-for="s in statusOptions" :key="s" :value="s">
        {{ taskStatusMeta[s].label }}
      </option>
    </select>
    <button type="button" class="secondary" @click="fetchData">刷新</button>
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
    {{ error }}
    <button type="button" class="text-button" @click="fetchData">重试</button>
  </div>

  <p v-if="loading && !board && !list" class="empty-state">正在加载任务…</p>

  <div v-else-if="viewMode === 'board' && board" class="board-scroll">
    <div class="board-grid">
      <section
        v-for="col in board.columns"
        :key="col.column"
        class="board-column"
      >
        <header class="board-column-header">
          <strong>{{ boardColumnMeta[col.column].label }}</strong>
          <span class="count">{{ col.totalCount }}</span>
        </header>
        <div class="board-column-body">
          <p v-if="!col.items.length" class="small muted column-empty">暂无任务</p>
          <TaskCard v-for="card in col.items" :key="card.id" :card="card" />
          <button
            v-if="col.items.length < col.totalCount"
            type="button"
            class="secondary"
            @click="loadMoreColumn(col.column, col.items.length)"
          >
            加载更多（剩余 {{ col.totalCount - col.items.length }}）
          </button>
        </div>
      </section>
    </div>
  </div>

  <section v-else-if="list" class="card">
    <p v-if="!list.items.length" class="empty-state">
      没有符合当前筛选条件的任务。
    </p>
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
              <RouterLink :to="`/tasks/${item.id}`">{{
                item.displayNumber
              }}</RouterLink>
            </td>
            <td>
              <RouterLink :to="`/tasks/${item.id}`">{{
                item.title
              }}</RouterLink>
            </td>
            <td>{{ item.projectName }}</td>
            <td>
              <RepositoryBadge :type="item.repositoryType" />
              <span class="mono small"> {{ item.sourceBranch.displayName }}</span>
            </td>
            <td>
              <StatusBadge :tone="taskStatusMeta[item.status].tone">{{
                taskStatusMeta[item.status].label
              }}</StatusBadge>
              <StatusBadge v-if="item.cancelRequested" tone="warning"
                >正在取消</StatusBadge
              >
            </td>
            <td>{{ item.selectedAgentName || '—' }}</td>
            <td class="small muted">
              {{ item.waitingReason || item.latestProgress || item.displayStage }}
            </td>
            <td class="small muted">{{ date(item.updatedAtUtc) }}</td>
          </tr>
        </tbody>
      </table>
    </div>
    <div v-if="list.totalCount > list.pageSize" class="pagination">
      <span class="small muted"
        >共 {{ list.totalCount }} 条 · 第 {{ list.page }} / {{ totalPages }}
        页</span
      >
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
</template>
