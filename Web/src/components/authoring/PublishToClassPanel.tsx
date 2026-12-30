import React, { useEffect, useState } from 'react';
import { apiFetch } from '../../api/client';

interface ProjectAuditState {
  starter: File | null;
  solved: File | null;
  ok: boolean;
  auditToken: string;
  starterSha256: string;
  uploaded: boolean;
  error: string;
  statusMsg: string;
}

export function PublishToClassPanel({
  app,
  accentColor,
  examId,
  examTitle,
  examDoc,
  onPublished,
}: {
  app: 'excel' | 'word' | 'powerpoint';
  accentColor: string;
  examId?: string;
  examTitle: string;
  examDoc: any | null;
  onPublished?: (info: { examId: string; examSetId: string; version: number; classId: string }) => void;
}) {
  const projects: any[] = (examDoc?.projects || []).filter((p: any) => (p.tasks || []).length > 0);
  const [classes, setClasses] = useState<any[]>([]);
  const [classId, setClassId] = useState('');
  const [mode, setMode] = useState<'assignment' | 'practice' | 'exam'>('assignment');
  const [states, setStates] = useState<Record<string, ProjectAuditState>>({});
  const [savedExamId, setSavedExamId] = useState(examId || '');
  const [savedVersion, setSavedVersion] = useState<number>(0);
  const [busyStep, setBusyStep] = useState('');
  const [stepMsg, setStepMsg] = useState('');
  const [stepErr, setStepErr] = useState('');
  const [publishedHistory, setPublishedHistory] = useState<any[]>([]);

  useEffect(() => {
    if (examId) setSavedExamId(examId);
  }, [examId]);

  useEffect(() => {
    apiFetch<any[]>('/api/lms/classes')
      .then((rows) => {
        const list = Array.isArray(rows) ? rows : [];
        setClasses(list);
        if (list.length > 0 && !classId) setClassId(list[0].id);
      })
      .catch(() => setClasses([]));
  }, []);

  const getSt = (pid: string): ProjectAuditState =>
    states[pid] || { starter: null, solved: null, ok: false, auditToken: '', starterSha256: '', uploaded: false, error: '', statusMsg: '' };

  const patchSt = (pid: string, patch: Partial<ProjectAuditState>) =>
    setStates((prev) => ({ ...prev, [pid]: { ...getSt(pid), ...patch } }));

  const auditOneProject = async (proj: any) => {
    const pid = String(proj.id || '');
    const st = getSt(pid);
    if (!st.starter || !st.solved) {
      patchSt(pid, { error: 'Vui lòng chọn đủ cả file gốc và file đáp án.' });
      return;
    }
    setBusyStep(`audit:${pid}`);
    setStepErr('');
    patchSt(pid, { error: '', statusMsg: 'Đang kiểm định…' });
    try {
      const fd = new FormData();
      fd.append('exam_json', JSON.stringify(examDoc));
      fd.append('project_id', pid);
      fd.append('starter_file', st.starter);
      fd.append('solved_file', st.solved);
      const res = await apiFetch<any>('/api/authoring/audit-pair', { method: 'POST', body: fd });
      if (res.ok && res.auditToken && res.starterSha256) {
        patchSt(pid, {
          ok: true,
          auditToken: res.auditToken,
          starterSha256: res.starterSha256,
          uploaded: false,
          statusMsg: `Đạt: gốc ${res.starterScore}/${res.starterMax} · đáp án ${res.solvedScore}/${res.solvedMax}`,
          error: '',
        });
      } else {
        patchSt(pid, {
          ok: false,
          auditToken: '',
          starterSha256: '',
          error: res.messageVi || `Không đạt (gốc ${res.starterScore}/${res.starterMax}, đáp án ${res.solvedScore}/${res.solvedMax}).`,
          statusMsg: '',
        });
      }
    } catch (e: any) {
      patchSt(pid, { ok: false, error: e?.message || 'Lỗi kiểm định project.', statusMsg: '' });
    } finally {
      setBusyStep('');
    }
  };

  const allAudited = projects.length > 0 && projects.every((p) => getSt(String(p.id)).ok && getSt(String(p.id)).auditToken);
  const allUploaded = projects.length > 0 && projects.every((p) => getSt(String(p.id)).uploaded);

  const publishAndAssign = async () => {
    setStepErr('');
    setStepMsg('');
    if (!allAudited) {
      setStepErr('Chưa thể giao đề: hãy kiểm định đạt tất cả các project trước.');
      return;
    }
    try {
      // Step 2: Save public exam (with per-project audit tokens & SHA-256)
      setBusyStep('save');
      let curId = savedExamId;
      let curVer = savedVersion;
      const body: any = {
        id: curId || undefined,
        app,
        title: examTitle || examDoc.title || `Đề ${app.toUpperCase()}`,
        is_public: true,
        exam: examDoc,
      };
      if (projects.length > 1) {
        body.project_audits = projects.map((p) => {
          const st = getSt(String(p.id));
          return { projectId: String(p.id), auditToken: st.auditToken, starterSha256: st.starterSha256 };
        });
      } else {
        const st0 = getSt(String(projects[0].id));
        body.audit_token = st0.auditToken;
        body.starter_sha256 = st0.starterSha256;
      }
      const saved = await apiFetch<any>('/api/authoring/exams', { method: 'POST', body: JSON.stringify(body) });
      curId = saved.id;
      curVer = saved.version;
      setSavedExamId(curId);
      setSavedVersion(curVer);

      // Step 3: Upload starter file for each project that isn't uploaded yet
      setBusyStep('upload');
      for (const proj of projects) {
        const pid = String(proj.id);
        const st = getSt(pid);
        if (st.uploaded) continue;
        if (!st.starter) throw new Error(`Thiếu file gốc của project '${proj.title || pid}'.`);
        const fd = new FormData();
        fd.append('project_id', pid);
        fd.append('file', st.starter);
        await apiFetch<any>(`/api/authoring/exams/${encodeURIComponent(curId)}/upload-starter`, { method: 'POST', body: fd });
        patchSt(pid, { uploaded: true, statusMsg: `${st.statusMsg} · Đã tải file gốc lên server` });
      }

      // Step 4: Publish to exam_set & assign to selected class
      setBusyStep('assign');
      const pub = await apiFetch<any>(`/api/authoring/exams/${encodeURIComponent(curId)}/publish-to-exam-set`, {
        method: 'POST',
        body: JSON.stringify({ class_id: classId, mode, max_attempts: 1, scoring_policy: 'highest' }),
      });
      const clsName = classes.find((c) => c.id === classId)?.name || classId || '(Chưa chọn lớp)';
      setPublishedHistory((h) => [
        { examSetId: pub.examSetId, version: pub.version, className: clsName, count: pub.questionCount, at: new Date().toLocaleTimeString() },
        ...h,
      ]);
      setStepMsg(`✓ Đã giao đề v${pub.version} (${pub.questionCount} câu) cho lớp ${clsName} (Mã bộ đề: ${pub.examSetId}).`);
      onPublished?.({ examId: curId, examSetId: pub.examSetId, version: pub.version, classId });
    } catch (e: any) {
      setStepErr(e?.message || 'Giao đề thất bại — trạng thái kiểm định đã đạt vẫn được giữ nguyên để bạn thử lại.');
    } finally {
      setBusyStep('');
    }
  };

  if (projects.length === 0) {
    return (
      <div className="card">
        <h3 style={{ marginTop: 0 }}>Giao đề cho lớp</h3>
        <p className="muted" style={{ margin: 0 }}>
          Chưa có đề thực hành nào có câu hỏi để giao. Hãy soạn và xác nhận đề ở tab <b>Soạn đề chuẩn</b> trước.
        </p>
      </div>
    );
  }

  return (
    <div className="card" style={{ borderLeft: `4px solid ${accentColor}`, marginTop: 16 }}>
      <h3 style={{ marginTop: 0 }}>Giao đề cho lớp ({projects.length} project)</h3>
      <div style={{ display: 'flex', gap: 10, flexWrap: 'wrap', marginBottom: 12, fontSize: 12.5 }}>
        <span className={`pill ${allAudited ? 'ok' : ''}`}>1. Kiểm định từng project ({projects.filter((p) => getSt(String(p.id)).ok).length}/{projects.length})</span>
        <span className={`pill ${savedVersion > 0 ? 'ok' : ''}`}>2. Xuất bản đề {savedVersion > 0 ? `(v${savedVersion})` : ''}</span>
        <span className={`pill ${allUploaded ? 'ok' : ''}`}>3. Tải file gốc lên</span>
        <span className={`pill ${publishedHistory.length > 0 ? 'ok' : ''}`}>4. Giao lớp</span>
      </div>

      <div style={{ display: 'grid', gap: 10, marginBottom: 12 }}>
        {projects.map((p) => {
          const pid = String(p.id);
          const st = getSt(pid);
          return (
            <div key={pid} style={{ border: '1px solid var(--border, #e2e8f0)', borderRadius: 8, padding: 10 }}>
              <div style={{ fontWeight: 700, marginBottom: 6 }}>
                Project: {p.title || pid} ({(p.tasks || []).length} câu)
              </div>
              <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr auto', gap: 8, alignItems: 'end' }}>
                <div>
                  <label className="field-label" style={{ fontSize: 12 }}>File gốc</label>
                  <input type="file" onChange={(e) => patchSt(pid, { starter: e.target.files?.[0] || null, ok: false, uploaded: false, auditToken: '', starterSha256: '' })} />
                </div>
                <div>
                  <label className="field-label" style={{ fontSize: 12 }}>File đáp án</label>
                  <input type="file" onChange={(e) => patchSt(pid, { solved: e.target.files?.[0] || null, ok: false, uploaded: false, auditToken: '', starterSha256: '' })} />
                </div>
                <button type="button" className="btn sm" disabled={busyStep !== ''} onClick={() => auditOneProject(p)}>
                  {busyStep === `audit:${pid}` ? 'Đang kiểm…' : 'Kiểm định'}
                </button>
              </div>
              {st.statusMsg && <div style={{ color: '#107C41', fontSize: 12.5, marginTop: 4 }}>✓ {st.statusMsg}</div>}
              {st.error && <div style={{ color: '#C50F1F', fontSize: 12.5, marginTop: 4 }}>✗ {st.error}</div>}
            </div>
          );
        })}
      </div>

      <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr auto', gap: 10, alignItems: 'end' }}>
        <div>
          <label className="field-label">Chọn lớp giao đề</label>
          <select className="input" value={classId} onChange={(e) => setClassId(e.target.value)} style={{ width: '100%' }}>
            <option value="">-- Chọn lớp --</option>
            {classes.map((c) => <option key={c.id} value={c.id}>{c.name} ({c.code})</option>)}
          </select>
        </div>
        <div>
          <label className="field-label">Chế độ</label>
          <select className="input" value={mode} onChange={(e) => setMode(e.target.value as any)} style={{ width: '100%' }}>
            <option value="assignment">Bài tập (Assignment)</option>
            <option value="practice">Luyện tập (Practice)</option>
            <option value="exam">Kiểm tra (Exam)</option>
          </select>
        </div>
        <button
          type="button"
          className="btn primary"
          disabled={!allAudited || busyStep !== ''}
          style={{ background: accentColor, borderColor: accentColor }}
          onClick={publishAndAssign}
        >
          {busyStep ? 'Đang xử lý…' : 'Xuất bản & Giao đề'}
        </button>
      </div>

      {stepErr && <div style={{ marginTop: 8, color: '#C50F1F', fontSize: 13 }}>✗ {stepErr}</div>}
      {stepMsg && <div style={{ marginTop: 8, color: '#107C41', fontSize: 13 }}>{stepMsg}</div>}

      {publishedHistory.length > 0 && (
        <div style={{ marginTop: 12, fontSize: 13 }}>
          <b>Đề đã giao trong phiên này:</b>
          <ul style={{ margin: '4px 0 0', paddingLeft: 18 }}>
            {publishedHistory.map((h) => (
              <li key={h.examSetId}>
                <code>{h.examSetId}</code> · v{h.version} · Lớp <b>{h.className}</b> · {h.count} câu ({h.at})
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}
