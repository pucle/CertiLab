import React, { useState } from 'react';
import { ssSet } from '../utils/storage';

interface ModeInfo {
  id: 'classic' | 'self_paced' | 'team_pk' | 'pvp_1v1' | 'race' | 'survival';
  name: string;
  badge: string;
  color: string;
  softBg: string;
  whenToUse: string;
  playerRange: string;
  scoring: string;
  syncType: string;
  features: { label: string; desc: string; toggleAt: string }[];
  steps: { host: string; player: string }[];
}

const MODES: ModeInfo[] = [
  {
    id: 'classic',
    name: 'Cổ điển (Classic)',
    badge: 'Đồng bộ theo câu',
    color: '#1D63D8',
    softBg: '#EBF2FD',
    whenToUse: 'Ôn tập cả lớp trên máy chiếu, giảng giải đáp án sau từng câu.',
    playerRange: '1 – 200 người chơi',
    scoring: 'Điểm cơ bản × độ chính xác × hệ số tốc độ + thưởng chuỗi đúng (streak).',
    syncType: 'Đồng bộ (Host chuyển câu)',
    features: [
      { label: 'Thời gian mỗi câu', desc: 'Tự khóa câu khi hết giờ hoặc khi tất cả đã nộp.', toggleAt: 'Tạo phòng → Thời gian câu (giây)' },
      { label: 'Đếm ngược & đọc đề', desc: 'Có khoảng 3-2-1 và giây đọc đề trước khi mở đáp án.', toggleAt: 'Tạo phòng → Đếm ngược / Đọc đề' },
      { label: 'Xáo câu & đáp án', desc: 'Xáo trộn thứ tự câu hỏi hoặc phương án A-D ở server (vẫn giữ đúng đáp án).', toggleAt: 'Tạo phòng → Xáo câu / Xáo đáp án' },
      { label: 'Bảng xếp hạng giữa trận', desc: 'Bật/tắt bảng xếp hạng sau mỗi câu.', toggleAt: 'Màn hình Host → Bảng xếp hạng' },
    ],
    steps: [
      { host: 'Tạo phòng → chiếu mã PIN 6 số & mã QR lên bảng.', player: 'Nhập mã PIN + biệt danh (hoặc MSSV nếu thi chính thức).' },
      { host: 'Bấm Bắt đầu → mọi người cùng xem câu 1.', player: 'Chọn/nhập đáp án trước khi đồng hồ về 0.' },
      { host: 'Hết giờ: công bố biểu đồ đáp án & giải thích.', player: 'Xem Đúng/Sai, điểm cộng và thứ hạng tức thì.' },
    ],
  },
  {
    id: 'self_paced',
    name: 'Tự chọn nhịp (Self-paced)',
    badge: 'Tự do theo tốc độ riêng',
    color: '#107C41',
    softBg: '#E8F5EE',
    whenToUse: 'Luyện tập tại phòng máy hoặc giao bài nhanh không cần chờ cả lớp.',
    playerRange: '1 – 200 người chơi',
    scoring: 'Điểm cơ bản × độ chính xác × hệ số tốc độ + thưởng chuỗi đúng.',
    syncType: 'Không đồng bộ (mỗi người tự chuyển câu)',
    features: [
      { label: 'Tự chuyển câu', desc: 'Học viên làm xong câu nào sang ngay câu tiếp theo.', toggleAt: 'Mặc định của chế độ Tự chọn nhịp' },
      { label: 'Tổng thời gian chung', desc: 'Cả phòng dùng chung thời hạn kết thúc trận.', toggleAt: 'Tạo phòng → Thời gian câu' },
      { label: 'Vào muộn', desc: 'Cho phép học viên tham gia sau khi đã bắt đầu.', toggleAt: 'Tạo phòng → Cho phép vào muộn' },
    ],
    steps: [
      { host: 'Tạo phòng và chia sẻ PIN / QR.', player: 'Vào phòng và chờ Host bấm Bắt đầu.' },
      { host: 'Theo dõi tiến độ câu hiện tại của từng người.', player: 'Tự làm từ câu 1 đến hết theo tốc độ riêng.' },
      { host: 'Bấm Kết thúc để chốt bảng xếp hạng.', player: 'Xem tổng điểm & số câu đúng cuối trận.' },
    ],
  },
  {
    id: 'team_pk',
    name: 'PK Đồng đội (Team PK)',
    badge: '2 – 4 đội',
    color: '#C43E1C',
    softBg: '#FCEDE8',
    whenToUse: 'Hoạt động nhóm, thi đua giữa các tổ hoặc lớp.',
    playerRange: '2 – 200 người chơi (chia 2–4 đội)',
    scoring: 'Điểm đội tính theo Trung bình thành viên hoặc Tổng điểm đội.',
    syncType: 'Đồng bộ theo câu',
    features: [
      { label: 'Chia đội tự động', desc: 'Hệ thống phân đều vào đội Đỏ / Xanh / Vàng / Tím (team_1..team_4).', toggleAt: 'Phòng chờ Host → Chia đội tự động' },
      { label: 'Cách tính điểm đội', desc: 'Chọn Trung bình (công bằng khi đội lệch người) hoặc Tổng điểm.', toggleAt: 'Tạo phòng → Cách tính điểm đội' },
      { label: 'Bảng xếp hạng đội', desc: 'Tổng hợp điểm theo từng đội ngay sau mỗi câu.', toggleAt: 'Mặc định của chế độ PK Đồng đội' },
    ],
    steps: [
      { host: 'Chọn số đội (2–4) và cách tính điểm.', player: 'Vào phòng → được xếp vào đội tự động.' },
      { host: 'Kiểm tra danh sách đội, bấm Bắt đầu.', player: 'Mỗi câu đúng đều cộng điểm cho cả đội.' },
      { host: 'Chiếu bảng xếp hạng đội & cá nhân.', player: 'Cùng đồng đội giữ chuỗi đúng để lật kèo.' },
    ],
  },
  {
    id: 'pvp_1v1',
    name: 'PvP 1v1 (Đối kháng loại trực tiếp)',
    badge: 'Theo nhánh đấu',
    color: '#7C3AED',
    softBg: '#F3EEFF',
    whenToUse: 'Giải đấu vòng loại trực tiếp, tạo không khí kịch tính ở cuối buổi.',
    playerRange: '2 – 64 người chơi',
    scoring: 'So điểm (và tổng thời gian nếu hòa) trong từng cặp đấu; người thua bị loại.',
    syncType: 'Đồng bộ theo vòng & cặp đấu',
    features: [
      { label: 'Ghép cặp tự động', desc: 'Hệ thống tạo nhánh đấu vòng 1, vòng 2…', toggleAt: 'Phòng chờ Host → Ghép cặp PvP 1v1' },
      { label: 'Chuyển vòng', desc: 'Host bấm qua vòng để loại người thua và ghép người thắng.', toggleAt: 'Màn hình Host → Qua vòng PvP' },
    ],
    steps: [
      { host: 'Bấm Ghép cặp PvP 1v1 trong phòng chờ.', player: 'Xem đối thủ cùng cặp đấu của mình.' },
      { host: 'Phát câu hỏi cho các cặp thi đấu.', player: 'Trả lời đúng và nhanh hơn đối thủ.' },
      { host: 'Qua vòng → chọn ra nhà vô địch cuối cùng.', player: 'Người thắng tiếp tục vòng sau.' },
    ],
  },
  {
    id: 'race',
    name: 'Đua tiến độ (Race)',
    badge: 'Đường đua trực tiếp',
    color: '#0E7490',
    softBg: '#E6F6FA',
    whenToUse: 'Thi tốc độ ôn tập nhanh trước giờ kiểm tra.',
    playerRange: '1 – 200 người chơi',
    scoring: 'Tiến độ hoàn thành + điểm chính xác & tốc độ.',
    syncType: 'Không đồng bộ (ai xong trước về đích trước)',
    features: [
      { label: 'Thanh tiến độ đường đua', desc: 'Hiển thị trực quan vị trí từng thí sinh trên màn chiếu.', toggleAt: 'Mặc định của chế độ Đua tiến độ' },
      { label: 'Tự làm theo tốc độ riêng', desc: 'Không bị chặn chờ người khác ở từng câu.', toggleAt: 'Mặc định của chế độ Đua tiến độ' },
    ],
    steps: [
      { host: 'Tạo phòng Đua tiến độ và chiếu PIN.', player: 'Vào phòng chờ xuất phát.' },
      { host: 'Theo dõi đường đua trực tiếp trên màn chiếu.', player: 'Bứt tốc hoàn thành tất cả các câu hỏi.' },
      { host: 'Chốt bục vinh quang top 3.', player: 'Xem hạng và điểm cuối cuộc đua.' },
    ],
  },
  {
    id: 'survival',
    name: 'Sinh tồn (Survival)',
    badge: 'Loại dần sau mỗi câu',
    color: '#B45309',
    softBg: '#FEF3E6',
    whenToUse: 'Thử thách "Rung chuông vàng" cuối chuyên đề MOS.',
    playerRange: '3 – 200 người chơi',
    scoring: 'Sau mỗi câu, loại N người thấp điểm/sai; còn 1 người duy nhất sẽ thắng.',
    syncType: 'Đồng bộ (loại sau mỗi câu)',
    features: [
      { label: 'Số người loại mỗi câu', desc: 'Chọn loại từ 1 đến 5 người mỗi lượt.', toggleAt: 'Tạo phòng → Số người bị loại mỗi câu' },
      { label: 'Trạng thái bị loại', desc: 'Người bị loại vẫn xem tiếp được nhưng không nộp thêm điểm.', toggleAt: 'Tự động xử lý tại server' },
    ],
    steps: [
      { host: 'Đặt số người bị loại mỗi câu (mặc định 1).', player: 'Vào phòng chờ thử thách sinh tồn.' },
      { host: 'Sau mỗi câu, công bố danh sách an toàn / bị loại.', player: 'Cố gắng trả lời đúng & không chậm nhất.' },
      { host: 'Còn lại người trụ cuối cùng → kết thúc trận.', player: 'Nhận danh hiệu Quán quân Sinh tồn.' },
    ],
  },
];

const DEMO_QUESTIONS = [
  {
    prompt: 'Trong Excel, hàm nào tính giá trị trung bình của một vùng ô có chứa số?',
    options: ['SUM', 'AVERAGE', 'COUNT', 'MAX'],
    correct: 1,
    explain: 'AVERAGE(range) tính trung bình cộng các ô số trong vùng.',
  },
  {
    prompt: 'Trong Word (MO-110), tính năng nào giúp tự động tạo Mục lục từ Heading 1/2/3?',
    options: ['Mail Merge', 'Track Changes', 'Table of Contents', 'SmartArt'],
    correct: 2,
    explain: 'Table of Contents (References) đọc các đoạn đã gán Heading style.',
  },
  {
    prompt: 'Trong PowerPoint (MO-310), muốn ẩn một slide khi trình chiếu nhưng không xóa thì làm gì?',
    options: ['Delete Slide', 'Hide Slide', 'Duplicate Slide', 'Reset Slide'],
    correct: 1,
    explain: 'Hide Slide (chuột phải vào slide → Hide Slide) giữ nguyên slide nhưng bỏ qua khi chiếu.',
  },
];

export function QuizModesPage({ onNavigate }: { onNavigate?: (tab: 'live-host' | 'live-play' | 'authoring') => void }) {
  const [selectedId, setSelectedId] = useState<ModeInfo['id']>('classic');
  const [demoOpen, setDemoOpen] = useState(false);
  const [demoIdx, setDemoIdx] = useState(0);
  const [demoPicked, setDemoPicked] = useState<number | null>(null);
  const [demoScore, setDemoScore] = useState(0);

  const active = MODES.find((m) => m.id === selectedId) || MODES[0];

  const startHostWithMode = (modeId: ModeInfo['id']) => {
    ssSet('mp_host_selected_mode', modeId);
    if (onNavigate) onNavigate('live-host');
    else window.location.href = '/to-chuc-thi-dau';
  };

  const resetDemo = () => {
    setDemoIdx(0);
    setDemoPicked(null);
    setDemoScore(0);
    setDemoOpen(true);
  };

  const q = DEMO_QUESTIONS[demoIdx];
  const isDemoDone = demoIdx >= DEMO_QUESTIONS.length;

  return (
    <div className="container" style={{ maxWidth: 1120, padding: '24px 16px 48px' }}>
      <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'flex-start', flexWrap: 'wrap', gap: 12, marginBottom: 20 }}>
        <div>
          <span className="pill" style={{ marginBottom: 6 }}>Thi đấu trực tiếp bằng mã PIN</span>
          <h1 style={{ margin: '4px 0 6px', fontSize: 26 }}>Giới thiệu các chế độ Quiz Live</h1>
          <p className="muted" style={{ margin: 0, maxWidth: 680 }}>
            Tất cả 6 chế độ dưới đây đều đã hoạt động thật trên máy chủ CertiLab. Chọn một chế độ để xem cách dùng, minh họa song song màn hình Chủ phòng / Người chơi, chơi thử không lưu điểm, hoặc tạo phòng ngay.
          </p>
        </div>
        <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
          <button
            type="button"
            className="btn"
            onClick={() => (onNavigate ? onNavigate('live-play') : (window.location.href = '/thi-dau'))}
          >
            Nhập mã PIN để chơi
          </button>
          <button
            type="button"
            className="btn primary"
            onClick={() => startHostWithMode(active.id)}
          >
            Tạo phòng với chế độ này
          </button>
        </div>
      </div>

      {/* Mode Cards Grid */}
      <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(170px, 1fr))', gap: 10, marginBottom: 20 }}>
        {MODES.map((m) => {
          const isSel = m.id === active.id;
          return (
            <button
              key={m.id}
              type="button"
              onClick={() => {
                setSelectedId(m.id);
                setDemoOpen(false);
              }}
              className="card"
              style={{
                textAlign: 'left',
                cursor: 'pointer',
                padding: '12px 14px',
                borderTop: `4px solid ${m.color}`,
                borderColor: isSel ? m.color : undefined,
                background: isSel ? m.softBg : undefined,
                boxShadow: isSel ? `0 0 0 1px ${m.color}` : undefined,
              }}
            >
              <div style={{ fontWeight: 700, fontSize: 14, color: m.color, marginBottom: 4 }}>{m.name}</div>
              <div className="muted" style={{ fontSize: 12 }}>{m.badge}</div>
            </button>
          );
        })}
      </div>

      {/* Selected Mode Detail */}
      <div className="card" style={{ borderLeft: `5px solid ${active.color}`, marginBottom: 20 }}>
        <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'flex-start', flexWrap: 'wrap', gap: 12, marginBottom: 16 }}>
          <div>
            <div style={{ display: 'flex', alignItems: 'center', gap: 8, flexWrap: 'wrap' }}>
              <h2 style={{ margin: 0, color: active.color }}>{active.name}</h2>
              <span style={{ fontSize: 12, fontWeight: 700, padding: '2px 9px', borderRadius: 999, background: active.softBg, color: active.color }}>
                {active.syncType}
              </span>
            </div>
            <p style={{ margin: '8px 0 0', fontSize: 14.5 }}>{active.whenToUse}</p>
          </div>
          <div style={{ display: 'flex', gap: 8, flexWrap: 'wrap' }}>
            <button type="button" className="btn" onClick={resetDemo}>
              Chơi thử (không lưu điểm)
            </button>
            <button
              type="button"
              className="btn primary"
              style={{ background: active.color, borderColor: active.color }}
              onClick={() => startHostWithMode(active.id)}
            >
              Tạo phòng {active.name}
            </button>
          </div>
        </div>

        <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(220px, 1fr))', gap: 12, marginBottom: 18 }}>
          <div style={{ background: 'var(--bg-subtle, #f8fafc)', borderRadius: 8, padding: 12 }}>
            <div className="muted" style={{ fontSize: 12, fontWeight: 600 }}>SỐ NGƯỜI CHƠI</div>
            <div style={{ fontWeight: 700, marginTop: 4 }}>{active.playerRange}</div>
          </div>
          <div style={{ background: 'var(--bg-subtle, #f8fafc)', borderRadius: 8, padding: 12 }}>
            <div className="muted" style={{ fontSize: 12, fontWeight: 600 }}>CÁCH TÍNH ĐIỂM</div>
            <div style={{ fontWeight: 600, fontSize: 13.5, marginTop: 4 }}>{active.scoring}</div>
          </div>
        </div>

        <h3 style={{ margin: '0 0 8px', fontSize: 15 }}>Tính năng & nơi bật/tắt</h3>
        <div style={{ overflowX: 'auto', marginBottom: 20 }}>
          <table className="tbl" style={{ width: '100%' }}>
            <thead>
              <tr>
                <th>Tính năng</th>
                <th>Tác dụng</th>
                <th>Bật / tắt ở đâu</th>
              </tr>
            </thead>
            <tbody>
              {active.features.map((f) => (
                <tr key={f.label}>
                  <td style={{ fontWeight: 600 }}>{f.label}</td>
                  <td>{f.desc}</td>
                  <td className="muted" style={{ fontSize: 12.5 }}>{f.toggleAt}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>

        <h3 style={{ margin: '0 0 10px', fontSize: 15 }}>Minh họa song song: Chủ phòng & Người chơi</h3>
        <div style={{ display: 'grid', gridTemplateColumns: '1fr 1fr', gap: 12 }}>
          <div style={{ border: '1px solid var(--border, #e2e8f0)', borderRadius: 8, padding: 12 }}>
            <div style={{ fontSize: 12, fontWeight: 700, color: active.color, marginBottom: 8 }}>MÀN HÌNH CHỦ PHÒNG (MÁY CHIẾU)</div>
            {active.steps.map((s, i) => (
              <div key={i} style={{ display: 'flex', gap: 8, marginBottom: 8, fontSize: 13.5 }}>
                <span style={{ fontWeight: 700, color: active.color }}>{i + 1}.</span>
                <span>{s.host}</span>
              </div>
            ))}
          </div>
          <div style={{ border: '1px solid var(--border, #e2e8f0)', borderRadius: 8, padding: 12 }}>
            <div style={{ fontSize: 12, fontWeight: 700, color: '#0F172A', marginBottom: 8 }}>MÀN HÌNH NGƯỜI CHƠI (ĐIỆN THOẠI / PC)</div>
            {active.steps.map((s, i) => (
              <div key={i} style={{ display: 'flex', gap: 8, marginBottom: 8, fontSize: 13.5 }}>
                <span style={{ fontWeight: 700 }}>{i + 1}.</span>
                <span>{s.player}</span>
              </div>
            ))}
          </div>
        </div>
      </div>

      {/* Interactive Demo Sandbox */}
      {demoOpen && (
        <div className="card" style={{ borderTop: `4px solid ${active.color}` }}>
          <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', marginBottom: 12 }}>
            <div>
              <span className="pill warn" style={{ marginRight: 8 }}>Bản chơi thử</span>
              <strong>Mô phỏng {active.name} — không lưu vào điểm thật</strong>
            </div>
            <button type="button" className="btn sm" onClick={() => setDemoOpen(false)}>Đóng bản thử</button>
          </div>
          {isDemoDone ? (
            <div style={{ textAlign: 'center', padding: '20px 10px' }}>
              <div style={{ fontSize: 22, fontWeight: 800, color: active.color }}>
                Hoàn tất chơi thử! Điểm mô phỏng: {demoScore} / {DEMO_QUESTIONS.length * 1000}
              </div>
              <p className="muted">Dữ liệu chơi thử không được lưu vào lịch sử hoặc cơ sở dữ liệu.</p>
              <div style={{ display: 'flex', justifyContent: 'center', gap: 10 }}>
                <button type="button" className="btn" onClick={resetDemo}>Chơi thử lại</button>
                <button type="button" className="btn primary" style={{ background: active.color, borderColor: active.color }} onClick={() => startHostWithMode(active.id)}>
                  Tạo phòng thật với {active.name}
                </button>
              </div>
            </div>
          ) : (
            <div>
              <div className="muted" style={{ fontSize: 12.5, marginBottom: 6 }}>
                Câu thử {demoIdx + 1} / {DEMO_QUESTIONS.length} · Điểm mô phỏng: <b>{demoScore}</b>
              </div>
              <h3 style={{ marginTop: 0 }}>{q.prompt}</h3>
              <div style={{ display: 'grid', gridTemplateColumns: 'repeat(auto-fit, minmax(220px, 1fr))', gap: 10, marginBottom: 12 }}>
                {q.options.map((opt, idx) => {
                  const picked = demoPicked !== null;
                  const isCorrect = idx === q.correct;
                  const isMine = idx === demoPicked;
                  let bg = '#FFFFFF';
                  let fg = '#0F172A';
                  let border = '1px solid #CBD5E1';
                  if (picked && isCorrect) {
                    bg = '#E8F5EE';
                    fg = '#0B5E31';
                    border = '2px solid #107C41';
                  } else if (picked && isMine && !isCorrect) {
                    bg = '#FDECEC';
                    fg = '#991B1B';
                    border = '2px solid #C50F1F';
                  }
                  return (
                    <button
                      key={opt}
                      type="button"
                      disabled={picked}
                      className="btn ghost"
                      style={{
                        justifyContent: 'flex-start',
                        padding: '12px 14px',
                        height: 'auto',
                        background: bg,
                        color: fg,
                        border,
                        opacity: 1,
                        fontWeight: 600,
                      }}
                      onClick={() => {
                        setDemoPicked(idx);
                        if (idx === q.correct) setDemoScore((s) => s + 1000);
                      }}
                    >
                      <strong style={{ marginRight: 8 }}>{String.fromCharCode(65 + idx)}.</strong> {opt}
                    </button>
                  );
                })}
              </div>
              {demoPicked !== null && (
                <div style={{ display: 'flex', justifyContent: 'space-between', alignItems: 'center', flexWrap: 'wrap', gap: 10 }}>
                  <div style={{ fontSize: 13.5 }}>
                    <b style={{ color: demoPicked === q.correct ? '#107C41' : '#C50F1F' }}>
                      {demoPicked === q.correct ? '✓ Chính xác!' : '✗ Chưa đúng.'}
                    </b>{' '}
                    {q.explain}
                  </div>
                  <button
                    type="button"
                    className="btn primary"
                    style={{ background: active.color, borderColor: active.color }}
                    onClick={() => {
                      setDemoIdx((i) => i + 1);
                      setDemoPicked(null);
                    }}
                  >
                    {demoIdx + 1 >= DEMO_QUESTIONS.length ? 'Xem kết quả thử' : 'Câu tiếp →'}
                  </button>
                </div>
              )}
            </div>
          )}
        </div>
      )}
    </div>
  );
}
