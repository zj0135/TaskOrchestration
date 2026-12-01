<script setup lang="ts">
import type { TaskCardDto } from '../api/contracts.generated'
import { date } from '../composables/forms'
import { taskStatusMeta } from '../composables/tasks'
import RepositoryBadge from './RepositoryBadge.vue'
import StatusBadge from './StatusBadge.vue'

defineProps<{ card: TaskCardDto }>()
</script>

<template>
  <RouterLink v-spotlight :to="`/tasks/${card.id}`" class="task-card spotlight">
    <div class="task-card-top">
      <span class="mono task-number">{{ card.displayNumber }}</span>
      <StatusBadge v-if="card.cancelRequested" tone="warning">正在取消</StatusBadge>
      <StatusBadge v-else :tone="taskStatusMeta[card.status].tone">
        {{ card.displayStage }}
      </StatusBadge>
    </div>

    <strong class="task-card-title">{{ card.title }}</strong>

    <div class="task-card-meta-row">
      <span class="task-card-project">{{ card.projectName }}</span>
      <RepositoryBadge :type="card.repositoryType" />
    </div>

    <div class="task-card-branch">
      <span class="branch-chip mono">{{ card.sourceBranch.displayName }}</span>
    </div>

    <p v-if="card.waitingReason" class="task-card-note warning-text">
      {{ card.waitingReason }}
    </p>
    <p v-else-if="card.latestProgress" class="task-card-note muted">
      {{ card.latestProgress }}
    </p>

    <div class="task-card-footer">
      <span class="task-card-agent">
        <span class="agent-dot" :class="{ assigned: !!card.selectedAgentName }" />
        {{ card.selectedAgentName || '待分配 Agent' }}
      </span>
      <span class="task-card-time mono">{{ date(card.updatedAtUtc) }}</span>
    </div>
  </RouterLink>
</template>
