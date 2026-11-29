<script setup lang="ts">
import { computed, onMounted } from 'vue'
import { useConnectionStore } from '../stores/connection'

const connection = useConnectionStore()
const statusLabel = computed(() => connection.loading ? '检查中' : connection.health ? 'API 已连接' : 'API 未连接')
const statusType = computed(() => connection.loading ? 'info' : connection.health ? 'success' : 'danger')
onMounted(() => void connection.refresh())
</script>

<template>
  <div class="shell">
    <aside class="sidebar">
      <div class="brand"><span class="brand-icon">T</span> TaskOrchestration</div>
      <div class="nav-label">工作空间</div>
      <RouterLink class="nav-item" to="/tasks">任务看板</RouterLink>
      <div class="sidebar-note">团队任务协作平台</div>
    </aside>
    <main>
      <header><h1>任务工作空间</h1><el-tag type="info">开发预览 · M0</el-tag></header>
      <section class="welcome">
        <div class="eyebrow">TASK ORCHESTRATION</div>
        <h2>从一个需求开始，让 Agent 完成工作。</h2>
        <p>发布任务、分配 Agent、跟踪进展与检查交付成果。</p>
        <el-alert title="工程骨架已建立。任务发布与看板将在后续阶段接入。" type="info" :closable="false" />
      </section>
      <section class="connection">
        <div><h3>服务连接</h3><p>检查当前界面与后端服务的连接状态。</p></div>
        <span role="status" aria-live="polite"><el-tag :type="statusType">{{ statusLabel }}</el-tag></span>
        <el-button :loading="connection.loading" @click="connection.refresh">重新检查</el-button>
        <p v-if="connection.error" class="error" role="alert">{{ connection.error }}</p>
      </section>
    </main>
  </div>
</template>
