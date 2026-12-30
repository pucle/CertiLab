import React, { useEffect, useState } from 'react';
import { API_BASE, apiFetch } from '../../api/client';

type SubjectApp = 'excel' | 'word' | 'powerpoint';
type ModeKind = 'quiz' | 'practice';
type InputWay = 'form' | 'outline' | 'prompt' | 'samples';

interface StructuredError {
  code: string;
  line: number;
  field: string;
  severity: string;
  reasonVi: string;
  reasonEn: string;
  fixVi: string;
  fixEn: string;
}

interface CheckSpec {
  type: string;
  app: SubjectApp;
  label: string;
  fields: string[];
  required: string[];
  help: string;
}

function downloadTextFile(filename: string, content: string) {
  const blob = new Blob([content], { type: 'text/plain;charset=utf-8' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = filename;
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 1500);
}

export function StrictAuthoringPanel({
  app,
  accentColor,
  onConfirmedDocument,
}: {
  app: SubjectApp;
  accentColor: string;
  onConfirmedDocument?: (kind: ModeKind, doc: any, auditToken?: string, starterSha256?: string) => void;
}) {
  const [kind, setKind] = useState<ModeKind>('practice');
  const [way, setWay] = useState<InputWay>('form');
  const [catalog, setCatalog] = useState<CheckSpec[]>([]);
  const [catalogLoading, setCatalogLoading] = useState(true);
  const [catalogError, setCatalogError] = useState('');
  const [samples, setSamples] = useState<any | null>(null);
  const [promptText, setPromptText] = useState('');
  const [outlineText, setOutlineText] = useState('');
  const [errors, setErrors] = useState<StructuredError[]>([]);
  const [warnings, setWarnings] = useState<StructuredError[]>([]);
  const [understanding, setUnderstanding] = useState<any | null>(null);
  const [parsedDoc, setParsedDoc] = useState<any | null>(null);
  const [msg, setMsg] = useState('');
  const [confirmed, setConfirmed] = useState(false);

  // Form builder state (Practice)
  const [examTitle, setExamTitle] = useState(`Đề thực hành ${app.toUpperCase()} mới`);
  const [selectedCheckType, setSelectedCheckType] = useState('');
  const [checkParams, setCheckParams] = useState<Record<string, string>>({});
  const [taskPrompt, setTaskPrompt] = useState('');
  const [taskPoints, setTaskPoints] = useState('1');
  const [taskHint, setTaskHint] = useState('');
  const [formTasks, setFormTasks] = useState<any[]>([]);

  // Form builder state (Quiz)
  const [qType, setQType] = useState<'mcq_single' | 'mcq_multi' | 'true_false' | 'short_text' | 'order'>('mcq_single');
  const [qPrompt, setQPrompt] = useState('');
  const [qOpts, setQOpts] = useState(['Lựa chọn A', 'Lựa chọn B', 'Lựa chọn C', 'Lựa chọn D']);
  const [qCorrect, setQCorrect] = useState('A');
  const [qShortAnswers, setQShortAnswers] = useState('');
  const [qPoints, setQPoints] = useState('1000');
  const [quizItems, setQuizItems] = useState<any[]>([]);

  // Starter / Solved pair audit state
  const [starterFile, setStarterFile] = useState<File | null>(null);
  const [solvedFile, setSolvedFile] = useState<File | null>(null);
  const [auditResult, setAuditResult] = useState<any | null>(null);
  const [auditToken, setAuditToken] = useState('');
  const [starterSha256, setStarterSha256] = useState('');

  const invalidateAudit = (clearPreview: boolean = false) => {
    setAuditResult(null);
    setAuditToken('');
    setStarterSha256('');
    setConfirmed(false);
    if (clearPreview) {
      setUnderstanding(null);
      setParsedDoc(null);
    }
  };

  const clearFeedback = () => {
    setErrors([]);
    setWarnings([]);
    setMsg('');
    setUnderstanding(null);
    setParsedDoc(null);
    setConfirmed(false);
  };

  const switchWay = (next: InputWay) => {
    clearFeedback();
    setWay(next);
  };

  const switchKind = (next: ModeKind) => {
    clearFeedback();
    setUnderstanding(null);
    invalidateAudit();
    setKind(next);
  };

  const loadCatalog = () => {
    setCatalogLoading(true);
    setCatalogError('');
    apiFetch<any>('/api/authoring/catalog')
      .then((d) => {
        const list: CheckSpec[] = (d?.byApp && d.byApp[app]) || [];
        setCatalog(list);
        if (list.length > 0) setSelectedCheckType(list[0].type);
        setCatalogLoading(false);
      })
      .catch((e: any) => {
        setCatalog([]);
        setCatalogError(e?.message || 'Không tải được danh sách kiểu kiểm tra từ máy chủ.');
        setCatalogLoading(false);
      });
  };

  useEffect(() => {
    loadCatalog();
    apiFetch<any>('/api/authoring/samples')
      .then((d) => setSamples(d))
      .catch(() => setSamples(null));
  }, [app]);

  useEffect(() => {
    apiFetch<any>(`/api/authoring/prompt?kind=${kind}&app=${app}`)
      .then((d) => setPromptText(d?.prompt || ''))
      .catch(() => setPromptText(''));
  }, [kind, app]);

  const activeSpec = catalog.find((c) => c.type === selectedCheckType) || null;
  const specByType = Object.fromEntries(catalog.map((c) => [c.type, c]));

  const suggestPromptFromSpec = () => {
    if (!activeSpec) return;
    const parts = Object.entries(checkParams)
      .filter(([, v]) => v.trim())
      .map(([k, v]) => `${k}=${v.trim()}`);
    setTaskPrompt(`[${activeSpec.label}] ${parts.join(', ')}`);
  };

  const addPracticeTask = () => {
    if (!activeSpec) return;
    const chk: any = { type: activeSpec.type, points: Number(taskPoints) || 1 };
    for (const [k, v] of Object.entries(checkParams)) {
      if (v.trim() !== '') chk[k] = v;
    }
    const next = [
      ...formTasks,
      {
        id: `t${formTasks.length + 1}`,
        text: taskPrompt.trim() || `${activeSpec.label}`,
        hints: taskHint.trim() ? [taskHint.trim()] : [],
        checks: [chk],
      },
    ];
    setFormTasks(next);
    setTaskPrompt('');
    setTaskHint('');
    invalidateAudit();
    setMsg(`Đã thêm câu ${next.length}: ${activeSpec.label} (${activeSpec.type}).`);
  };

  const addQuizQuestion = () => {
    const p: any = { prompt: qPrompt.trim() };
    if (qType === 'short_text') {
      p.acceptedAnswers = qShortAnswers.split('|').map((s) => s.trim()).filter(Boolean);
    } else if (qType === 'order') {
      const items = qOpts.map((s) => s.trim()).filter(Boolean);
      p.items = items;
      p.correctOrder = items;
    } else {
      const opts = qType === 'true_false' ? ['Đúng', 'Sai'] : qOpts.map((s) => s.trim()).filter(Boolean);
      const idxs = qCorrect
        .split(/[,;\s]+/)
        .map((tok) => tok.trim().toUpperCase())
        .filter(Boolean)
        .map((tok) => (tok >= 'A' && tok <= 'F' ? tok.charCodeAt(0) - 65 : Number(tok) - 1))
        .filter((n) => !Number.isNaN(n) && n >= 0 && n < opts.length);
      p.options = opts;
      p.correctIndices = idxs;
    }
    const next = [...quizItems, { qType, points: Number(qPoints) || 1000, payload: p }];
    setQuizItems(next);
    setQPrompt('');
    setConfirmed(false);
    setMsg(`Đã thêm câu quiz ${next.length} (${qType}).`);
  };

  const runValidateForm = async () => {
    setConfirmed(false);
    const doc =
      kind === 'practice'
        ? { title: examTitle, app, projects: [{ id: 'p1', title: 'Project 1', tasks: formTasks }] }
        : { title: examTitle, mode: 'classic', questions: quizItems };
    try {
      const res = await apiFetch<any>('/api/authoring/validate-strict', {
        method: 'POST',
        body: JSON.stringify({ kind, app, title: examTitle, document: doc }),
      });
      setErrors(res.errors || []);
      setWarnings(res.warnings || []);
      setUnderstanding(res.ok ? res.machineUnderstanding || null : null);
      setParsedDoc(res.ok ? doc : null);
      setMsg(res.ok ? '✓ Kiểm tra hợp lệ! Xem mục "Máy hiểu như sau" bên dưới để xác nhận.' : `✗ Phát hiện ${(res.errors || []).length} lỗi cần sửa.`);
    } catch (e: any) {
      setUnderstanding(null);
      setParsedDoc(null);
      setMsg(e.message || 'Không thể kiểm tra đề.');
    }
  };

  const runParseOutline = async () => {
    invalidateAudit(true);
    try {
      const res = await apiFetch<any>('/api/authoring/parse-outline', {
        method: 'POST',
        body: JSON.stringify({ kind, text: outlineText }),
      });
      setErrors(res.errors || []);
      setWarnings(res.warnings || []);
      setUnderstanding(res.ok ? res.machineUnderstanding || null : null);
      setParsedDoc(res.ok ? res.document || null : null);
      setMsg(res.ok ? '✓ Đọc dàn ý thành công! Xem mục "Máy hiểu như sau" để xác nhận.' : `✗ Chặn xuất bản: ${(res.errors || []).length} lỗi trong dàn ý.`);
    } catch (e: any) {
      setUnderstanding(null);
      setParsedDoc(null);
      setMsg(e.message || 'Không thể phân tích dàn ý.');
    }
  };

  const runAuditPair = async () => {
    const doc = parsedDoc || { title: examTitle, app, projects: [{ id: 'p1', title: 'Project 1', tasks: formTasks }] };
    if (!starterFile || !solvedFile) {
      setMsg('Vui lòng chọn đủ cả 2 file: file dữ liệu gốc và file đáp án.');
      return;
    }
    try {
      const fd = new FormData();
      fd.append('exam_json', JSON.stringify(doc));
      fd.append('starter_file', starterFile);
      fd.append('solved_file', solvedFile);
      const res = await apiFetch<any>('/api/authoring/audit-pair', { method: 'POST', body: fd });
      setAuditResult(res);
      setAuditToken(res.ok && res.auditToken ? res.auditToken : '');
      setStarterSha256(res.ok && res.starterSha256 ? res.starterSha256 : '');
      setMsg(res.messageVi || '');
    } catch (e: any) {
      setAuditToken('');
      setStarterSha256('');
      setMsg(e.message || 'Không thể kiểm định cặp file.');
    }
  };

  const copyPrompt = async () => {
    try {
      await navigator.clipboard.writeText(promptText);
      setMsg('Đã sao chép prompt mẫu (sinh trực tiếp từ schema & CheckSpecs.cs).');
    } catch {
      setMsg('Không truy cập được clipboard — hãy bôi đen và Ctrl+C.');
    }
  };

  const renderReadableUnderstanding = () => {
    const doc = parsedDoc;
    if (kind === 'practice' && doc?.projects?.length) {
      return (
        <div style={{ display: 'grid', gap: 10 }}>
          {doc.projects.map((p: any, pi: number) => (
            <div key={p.id || pi} style={{ border: '1px solid var(--border, #e2e8f0)', borderRadius: 8, padding: 12 }}>
              <div style={{ fontWeight: 700, marginBottom: 8 }}>
                Project {pi + 1}: {p.title || p.id}
                {p.template ? <span className="muted" style={{ fontWeight: 400 }}> · File gốc: <code>{p.template}</code></span> : null}
              </div>
              <div style={{ display: 'grid', gap: 8 }}>
                {(p.tasks || []).map((t: any, ti: number) => (
                  <div key={t.id || ti} style={{ background: 'var(--bg-subtle, #f8fafc)', borderRadius: 6, padding: 10, fontSize: 13.5 }}>
                    <div style={{ fontWeight: 600, marginBottom: 4 }}>
                      Câu {ti + 1}: {t.text}
                    </div>
                    {(t.checks || []).map((c: any, ci: number) => {
                      const label = specByType[c.type]?.label || c.type;
                      const parts: string[] = [];
                      if (c.sheet) parts.push(`Sheet "${c.sheet}"`);
                      if (c.cell) parts.push(`Ô ${c.cell}`);
                      if (c.range) parts.push(`Vùng ${c.range}`);
                      if (c.target) parts.push(`Đối tượng ${c.target}`);
                      if (c.property) parts.push(`Thuộc tính ${c.property}`);
                      if (c.expected !== undefined && c.expected !== '') parts.push(`Kết quả mong đợi: ${c.expected}`);
                      if (c.value !== undefined && c.value !== '') parts.push(`Giá trị: ${c.value}`);
                      if (Array.isArray(c.accept) && c.accept.length) parts.push(`Chấp nhận: ${c.accept.join(', ')}`);
                      return (
                        <div key={ci} style={{ display: 'flex', justifyContent: 'space-between', gap: 10, flexWrap: 'wrap', marginTop: 3 }}>
                          <span>
                            • <b>{label}</b> <span className="muted">({c.type})</span>
                            {parts.length ? ` — ${parts.join(' · ')}` : ''}
                          </span>
                          <span style={{ fontWeight: 700, color: accentColor }}>{c.points ?? 1} điểm</span>
                        </div>
                      );
                    })}
                  </div>
                ))}
              </div>
            </div>
          ))}
        </div>
      );
    }

    if (kind === 'quiz' && doc?.questions?.length) {
      return (
        <div style={{ display: 'grid', gap: 8 }}>
          {doc.questions.map((q: any, qi: number) => {
            const p = q.payload || {};
            const ansText =
              q.qType === 'short_text'
                ? (p.acceptedAnswers || []).join(' | ')
                : q.qType === 'order'
                ? (p.correctOrder || []).join(' → ')
                : (p.correctIndices || [])
                    .map((idx: number) => `${String.fromCharCode(65 + idx)} (${(p.options || [])[idx] ?? ''})`)
                    .join(', ');
            return (
              <div key={qi} style={{ background: 'var(--bg-subtle, #f8fafc)', borderRadius: 6, padding: 10, fontSize: 13.5 }}>
                <div style={{ display: 'flex', justifyContent: 'space-between', gap: 8 }}>
                  <strong>Câu {qi + 1}: {p.prompt || q.title}</strong>
                  <span style={{ fontWeight: 700, color: accentColor }}>{q.points ?? 1000} điểm</span>
                </div>
                <div className="muted" style={{ fontSize: 12.5, marginTop: 4 }}>
                  Loại: <b>{q.qType}</b> · Đáp án đúng: <b>{ansText || '—'}</b>
                </div>
              </div>
            );
          })}
        </div>
      );
    }

    return null;
  };

  return (
    <div style={{ display: 'grid', gap: 14 }}>
      <div className="card" style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: 10 }}>
        <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
          <button
            type="button"
            className={`btn sm ${kind === 'practice' ? 'primary' : ''}`}
            style={kind === 'practice' ? { background: accentColor, borderColor: accentColor } : undefined}
            onClick={() => switchKind('practice')}
          >
            Đề thực hành ({app.toUpperCase()})
          </button>
          <button
            type="button"
            className={`btn sm ${kind === 'quiz' ? 'primary' : ''}`}
            style={kind === 'quiz' ? { background: accentColor, borderColor: accentColor } : undefined}
            onClick={() => switchKind('quiz')}
          >
            Đề Quiz (5 loại câu)
          </button>
        </div>
        <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
          {([
            ['form', 'A. Biểu mẫu'],
            ['outline', 'B. Dàn ý văn bản'],
            ['prompt', 'C. Sao chép prompt'],
            ['samples', 'File mẫu & Dàn ý trống'],
          ] as [InputWay, string][]).map(([k, label]) => (
            <button
              key={k}
              type="button"
              className={`btn sm ${way === k ? 'primary' : 'ghost'}`}
              style={way === k ? { background: accentColor, borderColor: accentColor } : undefined}
              onClick={() => switchWay(k)}
            >
              {label}
            </button>
          ))}
        </div>
      </div>

      {msg && (
        <div className="card" style={{ padding: '10px 14px', borderLeft: `4px solid ${accentColor}`, fontSize: 13.5 }}>
          {msg}
        </div>
      )}

      {/* A. Form Builder */}
      {way === 'form' && (
        <div className="card">
          <h3 style={{ marginTop: 0 }}>
            A. Tạo đề bằng biểu mẫu có cấu trúc (0 AI · không đoán ý câu văn)
          </h3>
          <label className="field-label">Tiêu đề đề</label>
          <input
            className="input"
            value={examTitle}
            onChange={(e) => { setExamTitle(e.target.value); invalidateAudit(true); }}
            style={{ width: '100%', marginBottom: 12 }}
          />

          {kind === 'practice' ? (
            <div style={{ display: 'grid', gap: 10 }}>
              <div style={{ display: 'grid', gridTemplateColumns: '2fr 1fr', gap: 10 }}>
                <div>
                  <label className="field-label">
                    Loại kiểm tra {catalogLoading ? '(đang tải…)' : `(${catalog.length} loại từ CheckSpecs.cs)`}
                  </label>
                  {catalogLoading ? (
                    <div className="input" style={{ color: '#64748b' }}>Đang tải danh sách kiểu kiểm tra…</div>
                  ) : catalogError ? (
                    <div style={{ border: '1px solid #FCA5A5', background: '#FEF2F2', color: '#991B1B', borderRadius: 6, padding: '8px 10px', fontSize: 13, display: 'flex', justifyContent: 'space-between', alignItems: 'center', gap: 8 }}>
                      <span>{catalogError}</span>
                      <button type="button" className="btn sm" onClick={loadCatalog}>Thử lại</button>
                    </div>
                  ) : (
                    <select
                      className="input"
                      value={selectedCheckType}
                      onChange={(e) => { setSelectedCheckType(e.target.value); setCheckParams({}); }}
                      style={{ width: '100%' }}
                    >
                      {catalog.map((c) => (
                        <option key={c.type} value={c.type}>
                          {c.label} ({c.type})
                        </option>
                      ))}
                    </select>
                  )}
                </div>
                <div>
                  <label className="field-label">Điểm</label>
                  <input type="number" className="input" value={taskPoints} onChange={(e) => setTaskPoints(e.target.value)} style={{ width: '100%' }} />
                </div>
              </div>
              {activeSpec && (
                <div style={{ background: 'var(--bg-subtle, #f8fafc)', padding: 12, borderRadius: 8 }}>
                  <div className="muted" style={{ fontSize: 12.5, marginBottom: 8 }}>{activeSpec.help}</div>
                  <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(180px, 1fr))', gap: 8 }}>
                    {activeSpec.fields.map((f) => {
                      const isReq = activeSpec.required.some((r) => r.split('|').includes(f));
                      return (
                        <div key={f}>
                          <label className="field-label" style={{ fontSize: 12 }}>
                            {f}{isReq ? ' *' : ''}
                          </label>
                          <input
                            className="input"
                            value={checkParams[f] || ''}
                            onChange={(e) => setCheckParams((p) => ({ ...p, [f]: e.target.value }))}
                            style={{ width: '100%' }}
                          />
                        </div>
                      );
                    })}
                  </div>
                </div>
              )}
              <div>
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                  <label className="field-label">Câu đề hiển thị (sửa thoải mái, không làm đổi cách chấm)</label>
                  <button type="button" className="btn sm ghost" onClick={suggestPromptFromSpec}>Gợi ý câu đề</button>
                </div>
                <textarea className="input" rows={2} value={taskPrompt} onChange={(e) => setTaskPrompt(e.target.value)} style={{ width: '100%' }} />
              </div>
              <div>
                <label className="field-label">Gợi ý (Hint, tùy chọn)</label>
                <input className="input" value={taskHint} onChange={(e) => setTaskHint(e.target.value)} style={{ width: '100%' }} />
              </div>
              <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
                <button type="button" className="btn" disabled={!activeSpec} onClick={addPracticeTask}>+ Thêm câu vào đề ({formTasks.length})</button>
                <button type="button" className="btn primary" style={{ background: accentColor, borderColor: accentColor }} onClick={runValidateForm}>
                  Kiểm tra nghiêm ngặt &amp; Xem "Máy hiểu như sau"
                </button>
              </div>
            </div>
          ) : (
            <div style={{ display: 'grid', gap: 10 }}>
              <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 10 }}>
                <div>
                  <label className="field-label">Loại câu hỏi Quiz</label>
                  <select className="input" value={qType} onChange={(e) => setQType(e.target.value as any)} style={{ width: '100%' }}>
                    <option value="mcq_single">Trắc nghiệm 1 đáp án (mcq_single)</option>
                    <option value="mcq_multi">Trắc nghiệm nhiều đáp án (mcq_multi)</option>
                    <option value="true_false">Đúng / Sai (true_false)</option>
                    <option value="short_text">Điền ngắn (short_text)</option>
                    <option value="order">Sắp xếp thứ tự (order)</option>
                  </select>
                </div>
                <div>
                  <label className="field-label">Điểm</label>
                  <input type="number" className="input" value={qPoints} onChange={(e) => setQPoints(e.target.value)} style={{ width: '100%' }} />
                </div>
              </div>
              <div>
                <label className="field-label">Nội dung câu hỏi</label>
                <textarea className="input" rows={2} value={qPrompt} onChange={(e) => setQPrompt(e.target.value)} style={{ width: '100%' }} />
              </div>
              {qType === 'short_text' ? (
                <div>
                  <label className="field-label">Đáp án chấp nhận (ngăn cách bởi dấu |, giữ nguyên hoa/thường &amp; số 0 đầu)</label>
                  <input className="input" value={qShortAnswers} onChange={(e) => setQShortAnswers(e.target.value)} style={{ width: '100%' }} />
                </div>
              ) : (
                <>
                  {qType !== 'true_false' && (
                    <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 8 }}>
                      {qOpts.map((v, i) => (
                        <input
                          key={i}
                          className="input"
                          value={v}
                          placeholder={`Lựa chọn ${String.fromCharCode(65 + i)}`}
                          onChange={(e) => setQOpts((arr) => arr.map((x, j) => (j === i ? e.target.value : x)))}
                        />
                      ))}
                    </div>
                  )}
                  {qType !== 'order' && (
                    <div>
                      <label className="field-label">Đáp án đúng (ví dụ: A hoặc A, C)</label>
                      <input className="input" value={qCorrect} onChange={(e) => setQCorrect(e.target.value)} style={{ maxWidth: 200 }} />
                    </div>
                  )}
                </>
              )}
              <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
                <button type="button" className="btn" onClick={addQuizQuestion}>+ Thêm câu Quiz ({quizItems.length})</button>
                <button type="button" className="btn primary" style={{ background: accentColor, borderColor: accentColor }} onClick={runValidateForm}>
                  Kiểm tra nghiêm ngặt &amp; Xem "Máy hiểu như sau"
                </button>
              </div>
            </div>
          )}
        </div>
      )}

      {/* B. Bilingual Text Outline */}
      {way === 'outline' && (
        <div className="card">
          <h3 style={{ marginTop: 0 }}>B. Dàn ý văn bản (không cần biết JSON)</h3>
          <p className="muted" style={{ marginTop: 0, fontSize: 13 }}>
            Mỗi dòng theo dạng <code>Khóa: giá trị</code> (hỗ trợ cả tiếng Việt và tiếng Anh), khối nhiều dòng đặt trong <code>&lt;&lt;&lt; ... &gt;&gt;&gt;</code>. Không tự đoán đáp án hay bỏ qua dòng lỗi.
          </p>
          <textarea
            className="input"
            rows={14}
            value={outlineText}
            onChange={(e) => { setOutlineText(e.target.value); invalidateAudit(true); }}
            placeholder="Dán dàn ý văn bản vào đây hoặc nạp mẫu từ tab 'File mẫu & Dàn ý trống'..."
            style={{ width: '100%', fontFamily: 'Consolas, monospace', fontSize: 12.5, marginBottom: 10 }}
          />
          <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
            <button type="button" className="btn primary" style={{ background: accentColor, borderColor: accentColor }} onClick={runParseOutline}>
              Phân tích &amp; Kiểm tra nghiêm ngặt
            </button>
            {samples && (
              <button
                type="button"
                className="btn"
                onClick={() => {
                  invalidateAudit();
                  setOutlineText(
                    kind === 'quiz'
                      ? samples.quiz?.sampleOutline || ''
                      : samples.practice?.[app]?.sampleOutline || '',
                  );
                }}
              >
                Nạp dàn ý mẫu
              </button>
            )}
          </div>
        </div>
      )}

      {/* C. Copy Prompt */}
      {way === 'prompt' && (
        <div className="card">
          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: 8, marginBottom: 10 }}>
            <div>
              <h3 style={{ margin: 0 }}>C. Sao chép prompt cho công cụ chatbot bên ngoài</h3>
              <p className="muted" style={{ margin: '4px 0 0', fontSize: 13 }}>
                Prompt được sinh trực tiếp từ schema &amp; <code>Core/CheckSpecs.cs</code>. Kết quả dán về mục <b>B. Dàn ý văn bản</b> vẫn qua cùng bộ kiểm tra nghiêm ngặt.
              </p>
            </div>
            <button type="button" className="btn primary" style={{ background: accentColor, borderColor: accentColor }} onClick={copyPrompt}>
              Sao chép prompt
            </button>
          </div>
          <textarea
            readOnly
            className="input"
            rows={16}
            value={promptText}
            style={{ width: '100%', fontFamily: 'Consolas, monospace', fontSize: 12.5 }}
          />
        </div>
      )}

      {/* Samples & Blank Outlines + Verified Binary Bundles */}
      {way === 'samples' && (
        <div className="card">
          <h3 style={{ marginTop: 0 }}>Tải bộ mẫu đầy đủ: file gốc, file đáp án, dàn ý &amp; prompt</h3>
          {!samples ? (
            <p className="muted">Đang tải danh sách mẫu…</p>
          ) : (
            <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(220px, 1fr))', gap: 12 }}>
              <div style={{ border: '1px solid var(--border, #e2e8f0)', borderRadius: 8, padding: 12, minWidth: 0, overflow: 'hidden' }}>
                <div style={{ fontWeight: 700, marginBottom: 8 }}>Đề Quiz (đủ 5 loại câu)</div>
                <div style={{ display: 'grid', gap: 6 }}>
                  <button type="button" className="btn sm" style={{ width: '100%', whiteSpace: 'normal', textAlign: 'center', boxSizing: 'border-box' }} onClick={() => downloadTextFile('quiz-sample.txt', samples.quiz.sampleOutline)}>Tải dàn ý mẫu</button>
                  <button type="button" className="btn sm ghost" style={{ width: '100%', whiteSpace: 'normal', textAlign: 'center', boxSizing: 'border-box' }} onClick={() => downloadTextFile('quiz-blank.txt', samples.quiz.blankOutline)}>Tải dàn ý trống</button>
                  <button type="button" className="btn sm ghost" style={{ width: '100%', whiteSpace: 'normal', textAlign: 'center', boxSizing: 'border-box' }} onClick={() => downloadTextFile('quiz-prompt.txt', samples.quiz.prompt)}>Tải prompt mẫu</button>
                </div>
              </div>
              {(['excel', 'word', 'powerpoint'] as SubjectApp[]).map((a) => {
                const b = samples.practice[a]?.bundle;
                const ext = a === 'excel' ? '.xlsx' : a === 'word' ? '.docx' : '.pptx';
                const btnStyle: React.CSSProperties = {
                  width: '100%',
                  maxWidth: '100%',
                  whiteSpace: 'normal',
                  wordBreak: 'break-word',
                  textAlign: 'center',
                  textDecoration: 'none',
                  boxSizing: 'border-box',
                  lineHeight: 1.3,
                  padding: '7px 10px',
                };
                return (
                  <div key={a} style={{ border: '1px solid var(--border, #e2e8f0)', borderRadius: 8, padding: 12, minWidth: 0, overflow: 'hidden' }}>
                    <div style={{ fontWeight: 700, marginBottom: 8 }}>Thực hành {a.toUpperCase()}</div>
                    <div style={{ display: 'grid', gap: 6 }}>
                      {b && (
                        <>
                          <a className="btn sm primary" style={btnStyle} href={`${API_BASE}${b.starterUrl}`} download={b.starterName}>
                            File gốc ({ext})
                          </a>
                          <a className="btn sm" style={btnStyle} href={`${API_BASE}${b.solvedUrl}`} download={b.solvedName}>
                            File đáp án ({ext})
                          </a>
                          <a className="btn sm" style={btnStyle} href={`${API_BASE}${b.outlineUrl}`} download={b.outlineName}>
                            Dàn ý khớp file mẫu
                          </a>
                        </>
                      )}
                      <button type="button" className="btn sm ghost" style={btnStyle} onClick={() => downloadTextFile(`${a}-blank.txt`, samples.practice[a].blankOutline)}>Dàn ý trống</button>
                      <button type="button" className="btn sm ghost" style={btnStyle} onClick={() => downloadTextFile(`${a}-prompt.txt`, samples.practice[a].prompt)}>Prompt mẫu</button>
                    </div>
                  </div>
                );
              })}
            </div>
          )}
        </div>
      )}

      {/* Structured Error Table */}
      {(errors.length > 0 || warnings.length > 0) && (
        <div className="card" style={{ borderLeft: `4px solid ${errors.length > 0 ? '#C50F1F' : '#B45309'}` }}>
          <h4 style={{ margin: '0 0 8px', color: errors.length > 0 ? '#C50F1F' : '#B45309' }}>
            {errors.length > 0 ? `Chặn xuất bản: ${errors.length} lỗi cần sửa` : `Cảnh báo: ${warnings.length}`}
          </h4>
          <div style={{ overflowX: 'auto' }}>
            <table className="tbl" style={{ width: '100%', fontSize: 12.5 }}>
              <thead>
                <tr>
                  <th>Dòng</th>
                  <th>Mã lỗi</th>
                  <th>Trường</th>
                  <th>Lý do</th>
                  <th>Cách sửa</th>
                </tr>
              </thead>
              <tbody>
                {[...errors, ...warnings].map((e, i) => (
                  <tr key={i}>
                    <td>{e.line || '—'}</td>
                    <td><code>{e.code}</code></td>
                    <td><code>{e.field}</code></td>
                    <td>{e.reasonVi}</td>
                    <td className="muted">{e.fixVi}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </div>
      )}

      {/* Practical Starter/Solved Pair Audit */}
      {kind === 'practice' && (
        <div className="card">
          <h4 style={{ margin: '0 0 6px' }}>Kiểm định trước khi xuất bản: File gốc (0 điểm) &amp; File đáp án (đủ điểm)</h4>
          <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 10, marginBottom: 10 }}>
            <div>
              <label className="field-label">File dữ liệu gốc</label>
              <input type="file" onChange={(e) => { setStarterFile(e.target.files?.[0] || null); invalidateAudit(); }} />
            </div>
            <div>
              <label className="field-label">File đáp án</label>
              <input type="file" onChange={(e) => { setSolvedFile(e.target.files?.[0] || null); invalidateAudit(); }} />
            </div>
          </div>
          <button type="button" className="btn sm" onClick={runAuditPair}>Chạy kiểm định cặp file</button>
          {auditResult && (
            <div style={{ marginTop: 8, fontSize: 13, color: auditResult.ok ? '#107C41' : '#C50F1F' }}>
              <b>{auditResult.messageVi}</b> (Gốc: {auditResult.starterScore}/{auditResult.starterMax} · Đáp án: {auditResult.solvedScore}/{auditResult.solvedMax})
              {auditResult.ok && auditToken && <span className="muted"> · Đã cấp chứng nhận kiểm định từ máy chủ.</span>}
            </div>
          )}
        </div>
      )}

      {/* "Máy hiểu như sau" Confirmation Screen (human-readable first, raw JSON hidden in <details>) */}
      {understanding && errors.length === 0 && (
        <div className="card" style={{ borderLeft: '4px solid #107C41' }}>
          <h3 style={{ marginTop: 0, color: '#107C41' }}>Máy hiểu như sau — Xác nhận trước khi xuất bản</h3>
          {renderReadableUnderstanding()}
          <details style={{ marginTop: 10 }}>
            <summary className="muted" style={{ cursor: 'pointer', fontSize: 12.5 }}>Xem chi tiết JSON</summary>
            <pre style={{ background: 'var(--bg-subtle, #f8fafc)', padding: 12, borderRadius: 8, fontSize: 12, maxHeight: 240, overflow: 'auto', marginTop: 6 }}>
              {JSON.stringify(understanding, null, 2)}
            </pre>
          </details>
          <label style={{ display: 'flex', alignItems: 'center', gap: 8, marginTop: 12, fontSize: 13.5, cursor: 'pointer' }}>
            <input
              type="checkbox"
              style={{ width: 'auto', margin: 0, flexShrink: 0 }}
              checked={confirmed}
              onChange={(e) => setConfirmed(e.target.checked)}
            />
            <span>Tôi đã đọc và xác nhận logic chấm trên là chính xác.</span>
          </label>
          <div style={{ marginTop: 10 }}>
            <button
              type="button"
              disabled={!confirmed}
              className="btn primary"
              style={{ background: accentColor, borderColor: accentColor }}
              onClick={() => onConfirmedDocument?.(kind, parsedDoc, auditToken, starterSha256)}
            >
              Xác nhận &amp; Đưa vào đề thi
            </button>
          </div>
        </div>
      )}
    </div>
  );
}
