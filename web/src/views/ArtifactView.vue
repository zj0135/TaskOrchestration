<template>
  <section class="page" v-if="detail">
    <div class="detail-breadcrumb small muted">
      <RouterLink to="/tasks">任务看板</RouterLink>
      <span>/</span>
      <RouterLink :to="`/tasks/${detail.task.id}`" class="mono">
        {{ detail.task.displayNumber }}
      </RouterLink>
      <span>/</span>
      <span>成果与交付</span>
    </div>

    <header class="page-hero">
      <div class="page-hero-copy">
        <div class="task-head-meta">
          <span class="mono hero-eyebrow-inline">{{ detail.task.displayNumber }}</span>
          <StatusBadge :tone="taskStatusMeta[detail.task.status].tone">
            {{ taskStatusMeta[detail.task.status].label }}
          </StatusBadge>
          <StatusBadge
            v-if="detail.task.deliveryStatus !== 'None' && detail.task.deliveryStatus !== 'Pending'"
            :tone="deliveryTone(detail.task.deliveryStatus)"
          >
            {{ deliveryStatusLabel(detail.task.deliveryStatus) }}
          </StatusBadge>
          <span class="mono small muted">需求 v{{ currentRequirementVersion }}</span>
          <RepositoryBadge :type="detail.repositoryType" />
          <StatusBadge :tone="connected ? 'success' : 'neutral'">
            {{ connected ? '实时同步' : '重连中' }}
          </StatusBadge>
        </div>
        <h1 class="hero-title">{{ detail.task.title }}</h1>
      </div>

      <div class="heading-actions">
        <div v-if="changeSetArtifacts.length > 0" class="artifact-version-picker">
          <span class="muted small">成果版本</span>
          <UiSelect
            :model-value="artifactId"
            :options="artifactSelectOptions"
            aria-label="选择成果版本"
            compact
            @update:model-value="switchArtifact"
          />
        </div>

        <RouterLink class="button-link secondary" :to="`/tasks/${detail.task.id}`">
          返回任务详情
        </RouterLink>

        <button
          v-if="canContinue"
          type="button"
          class="secondary"
          :disabled="submittingContinue"
          @click="showContinueModal = true"
        >
          继续修改
        </button>

        <button
          v-if="detail.task.deliveryStatus === 'Uncertain'"
          type="button"
          class="primary"
          :disabled="verifying"
          @click="verifyDelivery"
        >
          {{ verifying ? '核实中…' : '核实远端交付' }}
        </button>

        <button
          v-else-if="canShowDeliverButton"
          type="button"
          class="primary"
          :disabled="!canSubmitDelivery || delivering"
          @click="deliverTask"
        >
          {{ delivering ? '交付中…' : deliverButtonLabel }}
        </button>
      </div>
    </header>

    <div v-if="errorMessage" class="banner error">{{ errorMessage }}</div>
    <div v-if="successMessage" class="banner success">{{ successMessage }}</div>

    <div v-if="isStaleArtifact" class="banner error">
      当前查看的成果对应需求 v{{ currentRequirementVersion }}，任务最新需求已变更为 v{{ detail.task.requirementVersion }}。
      该旧版成果已失效，不能直接交付；请切换至最新成果版本或等待新一轮执行完成。
    </div>

    <div v-if="detail.task.deliveryStatus === 'Uncertain'" class="banner warn">
      <strong>交付结果待核实：</strong>
      {{ detail.delivery?.errorMessage || '远端交付过程中出现连接中断或超时，系统尚未确认远端状态。请点击“核实远端交付”检查仓库日志，系统不会自动重推覆盖。' }}
    </div>

    <div v-else-if="detail.task.deliveryStatus === 'Failed' && detail.delivery?.errorMessage" class="banner error">
      <strong>上次交付失败：</strong>{{ detail.delivery.errorMessage }}
    </div>

    <section v-spotlight class="artifact-summary-strip card spotlight">
      <div class="summary-stat">
        <span class="summary-label">基准版本</span>
        <strong class="mono">{{ changes?.baseRevision || activeArtifact?.revision || '未知' }}</strong>
      </div>
      <div class="summary-stat">
        <span class="summary-label">改动统计</span>
        <strong class="mono">
          {{ changes?.changes.length ?? 0 }} 个文件 ·
          <span class="diff-add">+{{ changes?.addedLines ?? 0 }}</span>
          <span class="diff-del">-{{ changes?.deletedLines ?? 0 }}</span>
        </strong>
      </div>
      <div class="summary-stat">
        <span class="summary-label">验证门禁</span>
        <StatusBadge :tone="validationTone">{{ validationLabel }}</StatusBadge>
      </div>
      <div class="summary-stat">
        <span class="summary-label">交付目标</span>
        <strong class="mono">{{ deliveryTargetText }}</strong>
      </div>
      <div class="summary-actions">
        <a
          class="button-link secondary"
          :href="`/api/artifacts/${artifactId}/content`"
          download
        >
          下载完整成果包
        </a>
      </div>
    </section>

    <div class="artifact-columns">
      <aside v-spotlight class="card spotlight artifact-files-panel">
        <div class="section-title">
          <h2>改动文件 <span class="count mono">{{ filteredFiles.length }}</span></h2>
        </div>

        <input
          v-model.trim="fileFilter"
          type="search"
          class="search"
          placeholder="过滤文件路径…"
        />

        <div v-if="loadingChanges" class="empty-state">正在加载变更清单…</div>
        <div v-else-if="!filteredFiles.length" class="empty-state">
          {{ changes?.changes.length ? '无匹配过滤条件的文件。' : '当前成果没有检测到文件改动。' }}
        </div>

        <ul v-else class="artifact-file-list">
          <li
            v-for="file in filteredFiles"
            :key="file.id"
            class="artifact-file-item"
            :class="{ selected: selectedFileId === file.id }"
          >
            <button type="button" class="artifact-file-button" @click="selectFile(file.id)">
              <div class="artifact-file-top">
                <StatusBadge :tone="changeKindMeta[file.kind].tone">
                  {{ changeKindMeta[file.kind].label }}
                </StatusBadge>
                <span class="artifact-file-counts mono">
                  <span v-if="file.addedLines > 0" class="diff-add">+{{ file.addedLines }}</span>
                  <span v-if="file.deletedLines > 0" class="diff-del">-{{ file.deletedLines }}</span>
                </span>
              </div>
              <div class="artifact-file-path mono" :title="file.path">{{ file.path }}</div>
              <div v-if="file.previousPath" class="muted artifact-file-prev mono">
                原路径：{{ file.previousPath }}
              </div>
              <div class="artifact-file-flags" v-if="file.isBinary || file.hasPropertyChanges || file.truncated">
                <span v-if="file.isBinary" class="tag">二进制</span>
                <span v-if="file.hasPropertyChanges" class="tag">属性变更</span>
                <span v-if="file.truncated" class="tag">大文件截断预览</span>
              </div>
            </button>
          </li>
        </ul>
      </aside>

      <section v-spotlight class="card spotlight artifact-diff-panel">
        <template v-if="selectedFile">
          <div class="diff-toolbar">
            <div class="diff-file-header">
              <div class="diff-file-title">
                <StatusBadge :tone="changeKindMeta[selectedFile.kind].tone">
                  {{ changeKindMeta[selectedFile.kind].label }}
                </StatusBadge>
                <h2 class="mono diff-path">{{ selectedFile.path }}</h2>
              </div>
              <p class="muted diff-size-meta mono">
                <span v-if="selectedFile.previousPath">原路径：{{ selectedFile.previousPath }} · </span>
                {{ formatBytes(selectedFile.beforeSizeBytes) }} → {{ formatBytes(selectedFile.afterSizeBytes) }}
              </p>
            </div>

            <div class="diff-controls">
              <div class="segmented" v-if="diff && !diff.isBinary">
                <button
                  type="button"
                  :class="{ active: diffMode === 'split' }"
                  @click="diffMode = 'split'"
                >
                  并排对比
                </button>
                <button
                  type="button"
                  :class="{ active: diffMode === 'unified' }"
                  @click="diffMode = 'unified'"
                >
                  Unified Diff
                </button>
              </div>
              <a
                v-if="selectedFile.kind !== 'Added' && Number(selectedFile.beforeSizeBytes) > 0"
                class="button-link secondary"
                :href="`/api/artifacts/${artifactId}/content?fileId=${selectedFile.id}&side=before`"
                download
              >
                下载变更前
              </a>
              <a
                v-if="selectedFile.kind !== 'Deleted'"
                class="button-link secondary"
                :href="`/api/artifacts/${artifactId}/content?fileId=${selectedFile.id}&side=after`"
                download
              >
                下载完整文件
              </a>
            </div>
          </div>

          <div v-if="loadingDiff" class="empty-state">正在加载文件 Diff…</div>
          <template v-else-if="diff">
            <div v-if="diff.truncated" class="banner warn">
              文件超出网页端预览上限，下方仅展示截断后的文本预览；完整未截断文件已保存在成果包中，可通过“下载完整文件”或“下载完整成果包”获取。
            </div>

            <section v-if="propertyRows.length > 0" class="property-diff-box">
              <h3>SVN / 文件属性变更</h3>
              <table class="simple-table">
                <thead>
                  <tr>
                    <th>属性名</th>
                    <th>变更前</th>
                    <th>变更后</th>
                  </tr>
                </thead>
                <tbody>
                  <tr v-for="prop in propertyRows" :key="prop.key">
                    <td class="mono">{{ prop.key }}</td>
                    <td class="mono">{{ prop.before ?? '（无）' }}</td>
                    <td class="mono">{{ prop.after ?? '（已删除）' }}</td>
                  </tr>
                </tbody>
              </table>
            </section>

            <div v-if="diff.isBinary" class="binary-placeholder">
              <p><strong>二进制文件暂不支持文本 Diff 预览。</strong></p>
              <p class="muted">
                变更前大小：{{ formatBytes(diff.beforeSizeBytes) }}；
                变更后大小：{{ formatBytes(diff.afterSizeBytes) }}。
                完整二进制内容已保存在成果包中，可使用上方下载按钮核对原文件。
              </p>
            </div>

            <div v-else-if="diffMode === 'split'" class="split-diff-wrapper">
              <div class="split-diff-pane">
                <div class="split-diff-head">变更前</div>
                <div class="diff-code">
                  <div
                    v-for="(row, index) in splitRows"
                    :key="`b-${index}`"
                    class="diff-line"
                    :class="row.leftKind"
                  >
                    <span class="diff-ln">{{ row.leftNumber ?? '' }}</span>
                    <span class="diff-content">{{ row.leftText }}</span>
                  </div>
                </div>
              </div>
              <div class="split-diff-pane">
                <div class="split-diff-head">变更后</div>
                <div class="diff-code">
                  <div
                    v-for="(row, index) in splitRows"
                    :key="`a-${index}`"
                    class="diff-line"
                    :class="row.rightKind"
                  >
                    <span class="diff-ln">{{ row.rightNumber ?? '' }}</span>
                    <span class="diff-content">{{ row.rightText }}</span>
                  </div>
                </div>
              </div>
            </div>

            <div v-else class="unified-diff-wrapper">
              <div
                v-for="(line, index) in unifiedLines"
                :key="index"
                class="diff-line"
                :class="unifiedLineClass(line)"
              >
                <span class="diff-content">{{ line }}</span>
              </div>
            </div>
          </template>
        </template>
        <div v-else class="empty-state">
          请从左侧选择一个改动文件以查看 Diff 对比与原文件下载。
        </div>
      </section>

      <aside class="artifact-side-panel">
        <div v-spotlight class="card spotlight">
          <h3>完成摘要</h3>
          <p class="detail-description" v-if="changes?.summary">{{ changes.summary }}</p>
          <p class="muted" v-else>本次交付候选暂无补充文字摘要。</p>

          <dl class="detail-meta-grid">
            <div>
              <dt>成果版本</dt>
              <dd class="mono">v{{ currentRequirementVersion }}</dd>
            </div>
            <div>
              <dt>创建时间</dt>
              <dd class="mono">{{ activeArtifact ? formatTime(activeArtifact.createdAtUtc) : '—' }}</dd>
            </div>
            <div>
              <dt>目标项目</dt>
              <dd>{{ detail.projectName }}</dd>
            </div>
            <div>
              <dt>源分支 / 路径</dt>
              <dd class="mono">{{ detail.task.sourceBranch.displayName }}</dd>
            </div>
          </dl>

          <template v-if="criteriaItems.length">
            <h4>验收标准</h4>
            <ul class="criteria-list">
              <li v-for="(item, idx) in criteriaItems" :key="idx">
                <span class="criteria-mark" :class="{ passed: validationPassedFresh }">
                  {{ validationPassedFresh ? '✓' : '○' }}
                </span>
                <span>{{ item }}</span>
              </li>
            </ul>
          </template>
        </div>

        <div v-spotlight class="card spotlight">
          <div class="section-title">
            <h3>自动化验证</h3>
            <StatusBadge :tone="validationTone">{{ validationLabel }}</StatusBadge>
          </div>

          <div v-if="loadingValidation" class="empty-state">正在加载验证报告…</div>
          <template v-else-if="validation">
            <p v-if="validation.message" class="muted">{{ validation.message }}</p>

            <div v-if="!validation.configured" class="banner warn">
              项目未配置自动验证命令，系统不会假定通过；交付前必须人工核对改动并勾选确认。
            </div>

            <ul v-if="validation.unverifiedReasons.length" class="unverified-list">
              <li v-for="(reason, idx) in validation.unverifiedReasons" :key="idx">
                {{ reason }}
              </li>
            </ul>

            <div v-if="validation.commands.length" class="validation-cmd-list">
              <div
                v-for="(cmd, idx) in validation.commands"
                :key="idx"
                class="validation-cmd-card"
              >
                <div class="validation-cmd-head">
                  <StatusBadge :tone="cmd.exitCode === 0 ? 'success' : 'danger'">
                    退出码 {{ cmd.exitCode }}
                  </StatusBadge>
                  <span class="muted mono">{{ formatDuration(cmd.durationMilliseconds) }}</span>
                </div>
                <div class="mono validation-cmd-line">
                  {{ cmd.executable }} {{ cmd.arguments.join(' ') }}
                </div>
                <pre v-if="cmd.output" class="validation-cmd-output">{{ cmd.output }}</pre>
                <p v-if="cmd.truncated" class="muted">命令输出已截断</p>
              </div>
            </div>
          </template>
        </div>

        <div v-spotlight class="card spotlight">
          <div class="section-title">
            <h3>交付与远端状态</h3>
            <StatusBadge :tone="deliveryTone(detail.task.deliveryStatus)">
              {{ deliveryStatusLabel(detail.task.deliveryStatus) }}
            </StatusBadge>
          </div>

          <dl class="detail-meta-grid" v-if="detail.delivery">
            <div>
              <dt>交付目标</dt>
              <dd class="mono">{{ detail.delivery.target }}</dd>
            </div>
            <div>
              <dt>交付方式</dt>
              <dd>{{ detail.delivery.mode === 'Automatic' ? '验证通过后自动交付' : '人工确认后交付' }}</dd>
            </div>
            <div v-if="detail.delivery.branch">
              <dt>远端分支</dt>
              <dd class="mono">{{ detail.delivery.branch }}</dd>
            </div>
            <div v-if="detail.delivery.revision">
              <dt>远端修订号</dt>
              <dd class="mono">{{ detail.delivery.revision }}</dd>
            </div>
            <div v-if="detail.delivery.deliveredAtUtc">
              <dt>交付时间</dt>
              <dd class="mono">{{ formatTime(detail.delivery.deliveredAtUtc) }}</dd>
            </div>
            <div v-if="detail.delivery.commitMessage">
              <dt>提交说明</dt>
              <dd>{{ detail.delivery.commitMessage }}</dd>
            </div>
          </dl>
          <p v-else class="muted">尚未发起交付</p>

          <div v-if="needsManualConfirmation && canShowDeliverButton" class="confirm-box">
            <label class="checkbox-row">
              <input v-model="confirmUnverified" type="checkbox" />
              <span>我已人工核对变更内容与验收标准，确认在无自动验证门禁或验证未通过的情况下继续交付。</span>
            </label>
          </div>

          <div class="delivery-card-actions" v-if="canShowDeliverButton || detail.task.deliveryStatus === 'Uncertain'">
            <button
              v-if="detail.task.deliveryStatus === 'Uncertain'"
              type="button"
              class="primary"
              :disabled="verifying"
              @click="verifyDelivery"
            >
              {{ verifying ? '核实中…' : '核实远端交付' }}
            </button>
            <button
              v-else
              type="button"
              class="primary"
              :disabled="!canSubmitDelivery || delivering"
              @click="deliverTask"
            >
              {{ delivering ? '交付中…' : deliverButtonLabel }}
            </button>
          </div>
        </div>
      </aside>
    </div>

    <UiModal
      :open="showContinueModal"
      title="继续修改需求"
      :subtitle="`提交后将升级任务需求至 v${(detail?.task.requirementVersion ?? 0) + 1}，旧版成果（v${currentRequirementVersion}）将标记为过期且不可再交付。`"
      size="md"
      @close="showContinueModal = false"
    >
      <label style="margin-top: 0">
        补充修改说明
        <textarea
          v-model="continueInstructions"
          rows="5"
          maxlength="4000"
          placeholder="请描述需要继续调整的功能点、边界情况或修补要求…"
        />
      </label>
      <div class="composer-meta small muted">
        <span class="mono">{{ continueInstructions.trim().length }} / 4000</span>
      </div>
      <template #footer>
        <button type="button" class="secondary" @click="showContinueModal = false">
          取消
        </button>
        <button
          type="button"
          class="primary"
          :disabled="submittingContinue || !continueInstructions.trim()"
          @click="submitContinue"
        >
          {{ submittingContinue ? '提交中…' : '确认继续修改' }}
        </button>
      </template>
    </UiModal>
  </section>

  <section class="page" v-else>
    <div v-if="errorMessage" class="banner error">{{ errorMessage }}</div>
    <div v-else class="card empty-state">
      <span class="loader-ring" aria-hidden="true" />
      <span>正在加载任务成果…</span>
    </div>
  </section>
</template>

<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref, watch } from 'vue'
import { RouterLink, useRoute, useRouter } from 'vue-router'
import { api, message } from '../api/client'
import type {
  ArtifactDto,
  ChangeKind,
  DeliveryStatus,
  FileDiffDto,
  TaskChangesDto,
  TaskDetailDto,
  TaskValidationDto,
} from '../api/contracts.generated'
import { subscribeTask } from '../api/signalr'
import {
  formatBytes,
  formatDuration,
  taskStatusMeta,
  type BadgeTone,
} from '../composables/tasks'
import { useFeedback } from '../stores/feedback'
import RepositoryBadge from '../components/RepositoryBadge.vue'
import StatusBadge from '../components/StatusBadge.vue'
import UiModal from '../components/UiModal.vue'
import UiSelect, { type SelectOption } from '../components/UiSelect.vue'

const route = useRoute()
const router = useRouter()
const feedback = useFeedback()

const taskId = computed(() => (route.params.id ? String(route.params.id) : ''))
const artifactId = computed(() =>
  route.params.artifactId ? String(route.params.artifactId) : '',
)

const detail = ref<TaskDetailDto | null>(null)
const artifacts = ref<ArtifactDto[]>([])
const changes = ref<TaskChangesDto | null>(null)
const validation = ref<TaskValidationDto | null>(null)
const selectedFileId = ref<string | null>(null)
const diff = ref<FileDiffDto | null>(null)

const loadingChanges = ref(false)
const loadingDiff = ref(false)
const loadingValidation = ref(false)
const delivering = ref(false)
const verifying = ref(false)
const submittingContinue = ref(false)
const connected = ref(false)

const fileFilter = ref('')
const diffMode = ref<'split' | 'unified'>('split')
const confirmUnverified = ref(false)
const showContinueModal = ref(false)
const continueInstructions = ref('')
const errorMessage = ref('')
const successMessage = ref('')

let stopSubscription: (() => void) | null = null

const changeKindMeta: Record<ChangeKind, { label: string; tone: BadgeTone }> = {
  Added: { label: '新增', tone: 'success' },
  Modified: { label: '修改', tone: 'info' },
  Deleted: { label: '删除', tone: 'danger' },
  Renamed: { label: '重命名', tone: 'warning' },
  Copied: { label: '复制', tone: 'info' },
  PropertyChanged: { label: '属性', tone: 'neutral' },
}

const changeSetArtifacts = computed(() =>
  artifacts.value
    .filter((item) => item.kind === 'ChangeSet')
    .sort((a, b) => b.createdAtUtc.localeCompare(a.createdAtUtc)),
)

const artifactSelectOptions = computed<SelectOption[]>(() =>
  changeSetArtifacts.value.map((item) => ({
    value: item.id,
    label: `需求 v${item.requirementVersion}`,
    meta: formatTime(item.createdAtUtc),
  })),
)

const activeArtifact = computed(
  () => artifacts.value.find((item) => item.id === artifactId.value) ?? null,
)

const currentRequirementVersion = computed(
  () =>
    changes.value?.requirementVersion ??
    activeArtifact.value?.requirementVersion ??
    detail.value?.task.requirementVersion ??
    1,
)

const isStaleArtifact = computed(() => {
  if (!detail.value) return false
  return currentRequirementVersion.value !== detail.value.task.requirementVersion
})

const filteredFiles = computed(() => {
  const list = changes.value?.changes ?? []
  const query = fileFilter.value.toLowerCase()
  if (!query) return list
  return list.filter(
    (item) =>
      item.path.toLowerCase().includes(query) ||
      (item.previousPath?.toLowerCase().includes(query) ?? false),
  )
})

const selectedFile = computed(
  () => changes.value?.changes.find((item) => item.id === selectedFileId.value) ?? null,
)

const criteriaItems = computed(() =>
  (detail.value?.task.acceptanceCriteria || '')
    .split(/\r?\n/)
    .map((line) => line.replace(/^[-*•\d.)\s]+/, '').trim())
    .filter(Boolean),
)

const validationPassedFresh = computed(
  () =>
    Boolean(
      validation.value &&
        validation.value.configured &&
        validation.value.passed &&
        validation.value.status === 'Passed' &&
        !isStaleArtifact.value,
    ),
)

const validationTone = computed<BadgeTone>(() => {
  if (!validation.value) return 'neutral'
  if (validation.value.status === 'Stale' || isStaleArtifact.value) return 'warning'
  if (!validation.value.configured) return 'warning'
  return validation.value.passed ? 'success' : 'danger'
})

const validationLabel = computed(() => {
  if (!validation.value) return '待加载'
  if (validation.value.status === 'Stale' || isStaleArtifact.value) return '已过期'
  if (!validation.value.configured) return '未配置'
  return validation.value.passed ? '通过' : '未通过'
})

const needsManualConfirmation = computed(
  () => !validation.value || !validation.value.configured || !validation.value.passed,
)

const canContinue = computed(
  () =>
    Boolean(detail.value?.task.allowedActions.includes('Continue')) &&
    !isStaleArtifact.value,
)

const canShowDeliverButton = computed(
  () =>
    Boolean(detail.value?.task.allowedActions.includes('Deliver')) &&
    detail.value?.task.deliveryStatus !== 'Succeeded',
)

const canSubmitDelivery = computed(() => {
  if (!canShowDeliverButton.value || isStaleArtifact.value) return false
  if (needsManualConfirmation.value && !confirmUnverified.value) return false
  return true
})

const deliverButtonLabel = computed(() =>
  detail.value?.repositoryType === 'Svn' ? '提交到 SVN' : '推送任务分支',
)

const deliveryTargetText = computed(() => {
  if (detail.value?.delivery?.revision) {
    return `${detail.value.delivery.target} (${detail.value.delivery.revision})`
  }
  if (detail.value?.delivery?.target) return detail.value.delivery.target
  return detail.value?.repositoryType === 'Svn'
    ? detail.value.task.sourceBranch.displayName
    : `task/${detail.value?.task.displayNumber ?? ''} → ${detail.value?.task.sourceBranch.displayName ?? ''}`
})

interface SplitRow {
  leftNumber: number | null
  rightNumber: number | null
  leftText: string
  rightText: string
  leftKind: 'ctx' | 'del' | 'empty'
  rightKind: 'ctx' | 'add' | 'empty'
}

const unifiedLines = computed(() =>
  diff.value?.unifiedDiff ? diff.value.unifiedDiff.replace(/\r\n/g, '\n').split('\n') : [],
)

const splitRows = computed<SplitRow[]>(() => {
  if (!diff.value) return []
  const unified = diff.value.unifiedDiff
  if (!unified) {
    const beforeLines = (diff.value.beforeText ?? '').replace(/\r\n/g, '\n').split('\n')
    const afterLines = (diff.value.afterText ?? '').replace(/\r\n/g, '\n').split('\n')
    const len = Math.max(beforeLines.length, afterLines.length)
    const rows: SplitRow[] = []
    for (let i = 0; i < len; i++) {
      rows.push({
        leftNumber: i < beforeLines.length ? i + 1 : null,
        rightNumber: i < afterLines.length ? i + 1 : null,
        leftText: beforeLines[i] ?? '',
        rightText: afterLines[i] ?? '',
        leftKind: i < beforeLines.length ? 'ctx' : 'empty',
        rightKind: i < afterLines.length ? 'ctx' : 'empty',
      })
    }
    return rows
  }

  const rows: SplitRow[] = []
  const lines = unified.replace(/\r\n/g, '\n').split('\n')
  let leftLine = 1
  let rightLine = 1
  const pendingDeletes: { num: number; text: string }[] = []
  const pendingAdds: { num: number; text: string }[] = []

  const flushChanges = () => {
    const count = Math.max(pendingDeletes.length, pendingAdds.length)
    for (let i = 0; i < count; i++) {
      const del = pendingDeletes[i]
      const add = pendingAdds[i]
      rows.push({
        leftNumber: del?.num ?? null,
        rightNumber: add?.num ?? null,
        leftText: del?.text ?? '',
        rightText: add?.text ?? '',
        leftKind: del ? 'del' : 'empty',
        rightKind: add ? 'add' : 'empty',
      })
    }
    pendingDeletes.length = 0
    pendingAdds.length = 0
  }

  for (const line of lines) {
    if (line.startsWith('--- ') || line.startsWith('+++ ')) continue
    if (line.startsWith('@@')) {
      flushChanges()
      const match = /^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@/.exec(line)
      if (match) {
        leftLine = Number(match[1])
        rightLine = Number(match[2])
      }
      continue
    }
    if (line.startsWith('-')) {
      pendingDeletes.push({ num: leftLine++, text: line.slice(1) })
    } else if (line.startsWith('+')) {
      pendingAdds.push({ num: rightLine++, text: line.slice(1) })
    } else if (line.startsWith('\\')) {
      continue
    } else {
      flushChanges()
      const text = line.startsWith(' ') ? line.slice(1) : line
      rows.push({
        leftNumber: leftLine++,
        rightNumber: rightLine++,
        leftText: text,
        rightText: text,
        leftKind: 'ctx',
        rightKind: 'ctx',
      })
    }
  }
  flushChanges()
  return rows
})

const propertyRows = computed(() => {
  if (!diff.value) return []
  const before = diff.value.beforeProperties ?? {}
  const after = diff.value.afterProperties ?? {}
  const keys = Array.from(new Set([...Object.keys(before), ...Object.keys(after)])).sort()
  return keys.map((key) => ({
    key,
    before: before[key] ?? null,
    after: after[key] ?? null,
  }))
})

function unifiedLineClass(line: string) {
  if (line.startsWith('@@')) return 'hunk'
  if (line.startsWith('+++') || line.startsWith('---')) return 'meta'
  if (line.startsWith('+')) return 'add'
  if (line.startsWith('-')) return 'del'
  return 'ctx'
}

function deliveryStatusLabel(status: DeliveryStatus): string {
  switch (status) {
    case 'Pending':
      return '待交付'
    case 'InProgress':
      return '交付中'
    case 'Uncertain':
      return '交付待核实'
    case 'Succeeded':
      return '已交付'
    case 'Failed':
      return '交付失败'
    default:
      return '未交付'
  }
}

function deliveryTone(status: DeliveryStatus): BadgeTone {
  switch (status) {
    case 'Succeeded':
      return 'success'
    case 'Uncertain':
      return 'warning'
    case 'Failed':
      return 'danger'
    case 'Pending':
    case 'InProgress':
      return 'info'
    default:
      return 'neutral'
  }
}

function formatTime(iso: string) {
  return new Date(iso).toLocaleString('zh-CN', { hour12: false })
}

async function loadOverview() {
  const currentTaskId = taskId.value
  const currentArtifactId = artifactId.value
  if (!currentTaskId || !currentArtifactId) return
  loadingChanges.value = true
  loadingValidation.value = true
  errorMessage.value = ''
  try {
    const [detailRes, artifactsRes, changesRes, validationRes] = await Promise.all([
      api<TaskDetailDto>(`/tasks/${currentTaskId}`),
      api<ArtifactDto[]>(`/tasks/${currentTaskId}/artifacts`),
      api<TaskChangesDto>(
        `/tasks/${currentTaskId}/changes?artifactId=${encodeURIComponent(currentArtifactId)}`,
      ),
      api<TaskValidationDto>(
        `/tasks/${currentTaskId}/validation?artifactId=${encodeURIComponent(currentArtifactId)}`,
      ),
    ])
    if (taskId.value !== currentTaskId || artifactId.value !== currentArtifactId) return
    detail.value = detailRes
    artifacts.value = artifactsRes
    changes.value = changesRes
    validation.value = validationRes

    const requestedFileId =
      typeof route.query.fileId === 'string' ? route.query.fileId : null
    const preferredFile =
      (requestedFileId && changesRes.changes.find((c) => c.id === requestedFileId)) ||
      changesRes.changes.find((c) => c.id === selectedFileId.value) ||
      changesRes.changes[0]
    selectedFileId.value = preferredFile?.id ?? null
    if (selectedFileId.value) {
      await loadDiff(selectedFileId.value, currentArtifactId)
    } else {
      diff.value = null
    }
  } catch (error) {
    if (taskId.value === currentTaskId && artifactId.value === currentArtifactId) {
      errorMessage.value = message(error)
    }
  } finally {
    loadingChanges.value = false
    loadingValidation.value = false
  }
}

async function loadDiff(fileId: string, targetArtifactId = artifactId.value) {
  if (!targetArtifactId || !fileId) return
  loadingDiff.value = true
  try {
    const res = await api<FileDiffDto>(
      `/artifacts/${targetArtifactId}/diff?fileId=${encodeURIComponent(fileId)}`,
    )
    if (artifactId.value === targetArtifactId) {
      diff.value = res
    }
  } catch (error) {
    if (artifactId.value === targetArtifactId) {
      errorMessage.value = message(error)
      diff.value = null
    }
  } finally {
    loadingDiff.value = false
  }
}

function selectFile(fileId: string) {
  selectedFileId.value = fileId
  void loadDiff(fileId)
}

function switchArtifact(target: string) {
  if (target && target !== artifactId.value) {
    void router.push(`/tasks/${taskId.value}/artifacts/${target}`)
  }
}

async function deliverTask() {
  if (!detail.value || !canSubmitDelivery.value) return
  const ok = await feedback.confirm({
    title: `确认${deliverButtonLabel.value}？`,
    message: '即将把当前成果提交至远端代码仓库，请确认 Diff 变更与目标分支无误。',
    detail: deliveryTargetText.value,
    confirmText: deliverButtonLabel.value,
    cancelText: '再核对一下',
    tone: 'primary',
  })
  if (!ok) return

  delivering.value = true
  errorMessage.value = ''
  successMessage.value = ''
  try {
    await api(`/tasks/${taskId.value}/deliver`, 'POST', {
      operationId: crypto.randomUUID(),
      expectedVersion: detail.value.task.version,
      requirementVersion: currentRequirementVersion.value,
      artifactId: artifactId.value,
      confirmUnverifiedCriteria: confirmUnverified.value,
    })
    successMessage.value = '交付请求已提交，系统正在执行远端交付…'
    feedback.success('系统正在执行远端仓库交付…', '交付请求已提交')
    await loadOverview()
  } catch (error) {
    const msg = message(error)
    errorMessage.value = msg
    feedback.error(msg, '交付失败')
  } finally {
    delivering.value = false
  }
}

async function verifyDelivery() {
  if (!detail.value) return
  verifying.value = true
  errorMessage.value = ''
  successMessage.value = ''
  try {
    await api(`/tasks/${taskId.value}/deliver/verify`, 'POST', {
      operationId: crypto.randomUUID(),
      expectedVersion: detail.value.task.version,
    })
    successMessage.value = '已发起远端交付状态核实…'
    feedback.info('正在核查远端提交记录…', '交付核实中')
    await loadOverview()
  } catch (error) {
    const msg = message(error)
    errorMessage.value = msg
    feedback.error(msg, '核实失败')
  } finally {
    verifying.value = false
  }
}

async function submitContinue() {
  if (!detail.value || !continueInstructions.value.trim()) return
  submittingContinue.value = true
  errorMessage.value = ''
  try {
    await api(`/tasks/${taskId.value}/continue`, 'POST', {
      operationId: crypto.randomUUID(),
      expectedVersion: detail.value.task.version,
      requirementVersion: detail.value.task.requirementVersion,
      artifactId: artifactId.value,
      instructions: continueInstructions.value.trim(),
    })
    showContinueModal.value = false
    continueInstructions.value = ''
    feedback.success('需求已升级，正在跳转至任务详情。', '已提交继续修改')
    await router.push(`/tasks/${taskId.value}`)
  } catch (error) {
    const msg = message(error)
    errorMessage.value = msg
    feedback.error(msg, '提交失败')
  } finally {
    submittingContinue.value = false
  }
}

async function connectLive() {
  stopSubscription?.()
  stopSubscription = await subscribeTask(taskId.value, {
    onTaskUpdated: () => {
      void loadOverview()
    },
    onEventsAdded: () => {},
    onReconnected: () => {
      void loadOverview()
    },
    onStateChange: (state) => {
      connected.value = state
    },
  })
}

watch([taskId, artifactId], ([nextTask, nextArtifact]) => {
  if (!nextTask || !nextArtifact) {
    stopSubscription?.()
    stopSubscription = null
    return
  }
  selectedFileId.value = null
  confirmUnverified.value = false
  successMessage.value = ''
  void loadOverview()
  void connectLive()
})

onMounted(() => {
  void loadOverview()
  void connectLive()
})

onUnmounted(() => {
  stopSubscription?.()
})
</script>
