<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import type {
  CleanupSummaryDto,
  RuntimeSettingsDto,
} from '../api/contracts.generated'
import { api, message, mutation } from '../api/client'
import { date, guardDraft } from '../composables/forms'
import { formatBytes } from '../composables/tasks'
import { useRuntime } from '../stores/runtime'
import { useFeedback } from '../stores/feedback'
import SettingsTabs from '../components/SettingsTabs.vue'
import StatusBadge from '../components/StatusBadge.vue'

const runtime = useRuntime(),
  feedback = useFeedback(),
  draft = ref<RuntimeSettingsDto | null>(null),
  saved = ref<RuntimeSettingsDto | null>(null),
  error = ref(''),
  notice = ref(''),
  loading = ref(true),
  busy = ref(false),
  cleaning = ref(false)

const dirty = computed(
    () => JSON.stringify(draft.value) !== JSON.stringify(saved.value),
  ),
  confirm = guardDraft(dirty),
  saveMutation = mutation()

async function load() {
  if (busy.value || !(await confirm())) return
  loading.value = true
  error.value = ''
  try {
    saved.value = await api<RuntimeSettingsDto>('/settings/runtime')
    draft.value = { ...saved.value }
  } catch (e) {
    error.value = message(e)
  } finally {
    loading.value = false
  }
}

onMounted(load)

async function save() {
  if (!draft.value || !saved.value || busy.value) return
  error.value = ''
  notice.value = ''
  if (draft.value.dispatcherReservedSlots >= draft.value.maxConcurrentRuns) {
    const msg = '分配保留槽位必须小于总并发数。'
    error.value = msg
    feedback.warning(msg, '参数校验未通过')
    return
  }
  busy.value = true
  try {
    saved.value = await saveMutation(
      '/settings/runtime',
      draft.value,
      saved.value.version,
    )
    draft.value = { ...saved.value }
    notice.value = `运行设置已保存 · 版本 ${saved.value.version}`
    feedback.success(`版本 ${saved.value.version} 已生效。`, '运行设置已保存')
  } catch (e) {
    const msg = message(e)
    error.value = msg
    feedback.error(msg, '保存失败')
  } finally {
    busy.value = false
  }
}

async function discard() {
  if ((await confirm()) && saved.value) {
    draft.value = { ...saved.value }
    error.value = ''
    notice.value = ''
    feedback.info('已还原到上次保存的运行参数。', '草稿已还原')
  }
}

async function runCleanupNow() {
  if (cleaning.value) return
  const ok = await feedback.confirm({
    title: '立即清理过期资源？',
    message: '将扫描并安全回收已过保留期的工作区与过期未绑定附件；失败待核查工作区将被保留。',
    confirmText: '开始清理扫描',
    cancelText: '取消',
    tone: 'warning',
  })
  if (!ok) return

  cleaning.value = true
  error.value = ''
  notice.value = ''
  try {
    const res = await api<CleanupSummaryDto>('/runtime/cleanup', 'POST')
    const msg = `回收 ${res.cleanedWorkspaces} 个工作区，保留 ${res.skippedWorkspaces} 个失败待核查工作区，清理 ${res.cleanedAttachments} 个过期未绑定附件。`
    notice.value = `清理扫描完成：${msg}`
    feedback.success(msg, '清理扫描完成')
    await runtime.refresh()
  } catch (e) {
    const msg = message(e)
    error.value = msg
    feedback.error(msg, '清理失败')
  } finally {
    cleaning.value = false
  }
}
</script>

<template>
  <section class="page-hero">
    <div class="page-hero-copy">
      <h1 class="hero-title">系统配置</h1>
    </div>
  </section>

  <SettingsTabs />

  <div v-if="error" class="alert error" role="alert">
    <span>{{ error }}</span>
    <button class="text-button" @click="load">重新加载配置</button>
  </div>
  <div v-if="notice" class="alert success" role="status">{{ notice }}</div>

  <div v-if="loading" class="card empty-state">
    <span class="loader-ring" aria-hidden="true" />
    <span>正在加载运行设置…</span>
  </div>

  <div v-else class="runtime-columns">
    <form v-if="draft" @submit.prevent="save">
      <fieldset :disabled="busy" class="runtime-form-stack">
        <section v-spotlight class="card spotlight">
          <div class="section-title">
            <h2>调度与并发</h2>
            <StatusBadge v-if="dirty" tone="warning">未保存</StatusBadge>
          </div>
          <div class="setting-row">
            <label for="concurrency">最大并发数</label>
            <input
              id="concurrency"
              v-model.number="draft.maxConcurrentRuns"
              type="number"
              min="1"
              required
            />
          </div>
          <div class="setting-row">
            <label for="reserved">分配 Agent 保留槽位</label>
            <input
              id="reserved"
              v-model.number="draft.dispatcherReservedSlots"
              type="number"
              min="0"
              :max="draft.maxConcurrentRuns - 1"
              required
            />
          </div>
          <div class="setting-row">
            <label for="retries">瞬时故障重试上限</label>
            <input
              id="retries"
              v-model.number="draft.transientRetryLimit"
              type="number"
              min="0"
              required
            />
          </div>
        </section>

        <section v-spotlight class="card spotlight">
          <div class="section-title">
            <h2>执行时限</h2>
          </div>
          <div class="setting-row">
            <label for="startup">Agent 启动超时</label>
            <div class="unit-input">
              <input
                id="startup"
                v-model.number="draft.agentStartupTimeoutSeconds"
                type="number"
                min="1"
                required
              /><span>秒</span>
            </div>
          </div>
          <div class="setting-row">
            <label for="run">单次运行超时</label>
            <div class="unit-input">
              <input
                id="run"
                v-model.number="draft.runTimeoutMinutes"
                type="number"
                min="1"
                required
              /><span>分钟</span>
            </div>
          </div>
          <div class="setting-row">
            <label for="cancel">取消等待时间</label>
            <div class="unit-input">
              <input
                id="cancel"
                v-model.number="draft.cancellationGraceSeconds"
                type="number"
                min="1"
                required
              /><span>秒</span>
            </div>
          </div>
        </section>

        <section v-spotlight class="card spotlight">
          <div class="section-title">
            <h2>工作区保留</h2>
          </div>
          <div class="setting-row">
            <label for="completed">完成任务工作区保留</label>
            <div class="unit-input">
              <input
                id="completed"
                v-model.number="draft.completedWorkspaceRetentionDays"
                type="number"
                min="1"
                required
              /><span>天</span>
            </div>
          </div>
          <div class="setting-row">
            <label for="failed">失败任务工作区保留</label>
            <div class="unit-input">
              <input
                id="failed"
                v-model.number="draft.failedWorkspaceRetentionDays"
                type="number"
                min="1"
                required
              /><span>天</span>
            </div>
          </div>
          <label class="checkbox">
            <input
              v-model="draft.autoCleanupWorkspaces"
              type="checkbox"
            />
            <span>启用到期工作区自动清理</span>
          </label>
        </section>

        <div v-spotlight class="card spotlight save-bar runtime-save">
          <span class="muted small">
            {{ dirty ? '修改尚未保存' : `当前版本 ${saved?.version}` }}
          </span>
          <button type="button" class="secondary" @click="discard">
            放弃修改
          </button>
          <button class="primary" type="submit" :disabled="!dirty">
            {{ busy ? '保存中…' : '保存设置' }}
          </button>
        </div>
      </fieldset>
    </form>

    <aside class="runtime-status">
      <section v-spotlight class="card spotlight">
        <div class="section-title">
          <h2>运行状态</h2>
          <button type="button" class="text-button" @click="runtime.refresh">刷新</button>
        </div>
        <p v-if="runtime.error" class="error-text">{{ runtime.error }}</p>
        <div class="runner-status">
          <span class="runner-icon" aria-hidden="true">
            <span
              class="runner-orb"
              :class="{
                online: runtime.status?.runnerOnline,
                active: (runtime.status?.activeWorkCount ?? 0) > 0,
              }"
            />
          </span>
          <div>
            <strong>Runner 节点</strong>
            <p class="small muted">
              最后心跳：{{ date(runtime.status?.lastHeartbeatAtUtc) }}
            </p>
          </div>
          <StatusBadge
            :tone="runtime.status?.runnerOnline ? 'success' : 'neutral'"
          >
            {{
              runtime.status
                ? runtime.status.runnerOnline
                  ? '在线'
                  : '离线'
                : '未知'
            }}
          </StatusBadge>
        </div>

        <div class="metrics">
          <div>
            <strong class="mono">{{ runtime.status?.activeWorkCount ?? '—' }}</strong>
            <span>活动工作</span>
          </div>
          <div>
            <strong class="mono">{{ runtime.status?.queuedWorkCount ?? '—' }}</strong>
            <span>排队工作</span>
          </div>
        </div>

        <h3>活动任务</h3>
        <p v-if="!runtime.status" class="muted small">暂时无法获取任务状态。</p>
        <p v-else-if="!runtime.status.activeTaskIds.length" class="muted small">
          当前没有活动任务。
        </p>
        <RouterLink
          v-for="id in runtime.status?.activeTaskIds"
          :key="id"
          :to="`/tasks/${id}`"
          class="active-task mono"
        >
          {{ id }}
        </RouterLink>
      </section>

      <section v-spotlight class="card spotlight">
        <div class="section-title">
          <h2>存储信息</h2>
          <button
            type="button"
            class="text-button"
            :disabled="cleaning"
            @click="runCleanupNow"
          >
            {{ cleaning ? '清理中…' : '立即清理过期资源' }}
          </button>
        </div>
        <dl class="storage-list">
          <div>
            <dt>SQLite 数据库</dt>
            <dd class="mono">{{ formatBytes(runtime.status?.storage.databaseBytes) }}</dd>
          </div>
          <div>
            <dt>任务工作区</dt>
            <dd class="mono">{{ formatBytes(runtime.status?.storage.workspaceBytes) }}</dd>
          </div>
          <div>
            <dt>成果文件</dt>
            <dd class="mono">{{ formatBytes(runtime.status?.storage.artifactBytes) }}</dd>
          </div>
        </dl>
        <p class="small muted">
          采样时间：{{ date(runtime.status?.storage.sampledAtUtc) }}
        </p>
        <details>
          <summary>查看存储路径</summary>
          <template v-if="runtime.status">
            <label>数据库</label>
            <code>{{ runtime.status.storage.databasePath }}</code>
            <label>工作区</label>
            <code>{{ runtime.status.storage.workspacePath }}</code>
            <label>成果文件</label>
            <code>{{ runtime.status.storage.artifactPath }}</code>
          </template>
          <p v-else class="muted">未知</p>
        </details>
      </section>

      <section v-if="runtime.status?.tools?.length" v-spotlight class="card spotlight">
        <h2>执行工具与环境核查</h2>
        <p v-if="!runtime.status.runnerOnline" class="small muted">
          当前暂无 Runner 在线，仅支持查看历史任务、报告与下载成果。
        </p>
        <ul class="attachment-list">
          <li v-for="tool in runtime.status.tools" :key="tool.name">
            <StatusBadge :tone="tool.available ? 'success' : 'warning'">
              {{ tool.available ? '可用' : '不可用' }}
            </StatusBadge>
            <span style="flex: 1">
              <strong>{{ tool.name }}</strong>
              <span class="small muted" style="display: block">{{ tool.detail }}</span>
            </span>
          </li>
        </ul>
      </section>
    </aside>
  </div>
</template>
