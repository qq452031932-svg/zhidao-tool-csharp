"""离线采集验收。仅使用虚构的搜索结果、回答和分享。"""
import tempfile
from pathlib import Path
import unittest

from test_collection_compatibility import Fetcher, Pool, result_block, CollectWorker
from test_collect_helper import RecordingChannel
from lxds.zhidao_parse import extract_collect_entries
from main import Session

A, B, C, D = [f'https://pan.baidu.com/s/1MockCode{x}' for x in 'ABCD']


def answer(text, kind='answer-text'):
    return f'<div class="{kind}">{text}</div>'


class AnswerResourcesTests(unittest.TestCase):
    def worker(self, body, snippet='', mode='precise', **options):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        fetcher = Fetcher({0: result_block('101', '求《模拟练习册》链接', snippet)}, {'101': body})
        worker = CollectWorker(keyword='模拟练习册', mode=mode, time_range='全部', count=1, pool=Pool(),
                               fetcher=fetcher, checkpoint_path=str(Path(temp.name) / 'checkpoint.json'), **options)
        return worker, fetcher

    def rows(self, *args, **kwargs):
        worker, _ = self.worker(*args, **kwargs)
        return [(row['资源链接'], row['提取码']) for row in worker.run()['items']]

    def test_later_answer_in_both_modes(self):
        for mode in ('precise', 'fuzzy'):
            with self.subTest(mode=mode):
                self.assertEqual([(B, 'bb22')], self.rows(
                    answer('没有了', 'best-text') + answer(f'{B} 提取码 bb22', 'answer-content'), mode=mode))

    def test_nested_answer_keeps_href_and_excludes_noise(self):
        html = (f'<div class="best-text"><div class="comment">{A} 提取码 aa11</div>'
                f'<div><a href="{B}?pwd=bb22&amp;v=1">打开网盘</a></div></div>'
                f'<aside>{C}?pwd=cc33</aside>')
        self.assertEqual([(B + '?pwd=bb22&v=1', 'bb22')], self.rows(html))

    def test_no_password_borrowing(self):
        self.assertEqual([(B, 'bb22')], self.rows(answer(f'资料甲 {A}。资料乙 {B} 提取码 bb22')))
        self.assertEqual([], self.rows(answer(A) + answer('提取码 aa11')))
        self.assertEqual(['aa11', ''], [x['pwd'] for x in extract_collect_entries(f'{A} 提取码 aa11 {B}')])

    def test_repeated_share_can_supply_a_missing_code(self):
        rows = self.rows(answer(f'{A} 完整地址 {A}?pwd=aa11'))
        self.assertEqual([(A, 'aa11')], rows)

    def test_incomplete_snippet_reads_detail_once_unless_disabled(self):
        for mode in ('precise', 'fuzzy'):
            worker, fetcher = self.worker(answer(f'{A} 提取码 aa11'), A, mode)
            self.assertEqual(1, worker.run()['found'])
            self.assertEqual(1, len(fetcher.detail_requests))
        worker, fetcher = self.worker(answer(f'{A} 提取码 aa11'), A, detail_mode=False)
        self.assertEqual(0, worker.run()['found'])
        self.assertFalse(fetcher.detail_requests)

    def test_complete_snippet_stays_fast(self):
        worker, fetcher = self.worker('', f'{A} 提取码 aa11')
        self.assertEqual(1, worker.run()['found'])
        self.assertFalse(fetcher.detail_requests)

    def test_excludes_unrelated_blocks_and_duplicate_answer_ids(self):
        html = (f'<div id="answer-content-123">{A} 提取码 aa11</div>'
                f'<div id="answer-content-123">{B} 提取码 bb22</div>'
                f'<aside>{answer(C + "?pwd=cc33")}</aside>'
                f'<div class="related">{answer(D + "?pwd=dd44")}</div>')
        worker, _ = self.worker(html)
        row, = worker.run()['items']
        self.assertEqual(A, row['资源链接'])
        self.assertFalse(row.get('backups'))

    def test_only_same_question_candidates_and_restore_to_host(self):
        body = ''.join(answer(f'{url} 提取码 {pwd}') for url,pwd in
                       [(A,'aa11'),(A,'aa11'),(B,'bb22'),(C,'cc33'),(D,'dd44')])
        worker, _ = self.worker(body)
        channel = RecordingChannel()
        session = Session(channel)
        session._worker = worker
        worker.on_item = session._on_item
        row, = worker.run()['items']
        self.assertEqual(A, row['资源链接'])
        expected = [{'link': B, 'pwd': 'bb22'}, {'link': C, 'pwd': 'cc33'}]
        self.assertEqual(expected, row.get('backups'))
        worker._save()
        worker.items.clear()
        worker.resume = True
        worker._restore()
        session._on_restored(worker.items)
        self.assertEqual([expected, expected], [f.get('backups') for f in channel.all('item')])

    def test_two_distinct_codes_stay_separate(self):
        entries = extract_collect_entries(f'{A} 提取码 aa11。资料乙 {B} 提取码 bb22')
        self.assertEqual(['aa11','bb22'], [e['pwd'] for e in entries])

    def test_domain_expansion_does_not_steal_an_explicit_keyword(self):
        from lxds.fuzzy_coverage import FuzzyCoverage
        worker, _ = self.worker('', mode='fuzzy')
        groups = FuzzyCoverage(worker, ['教程', '入门教程'], 3, 90)
        self.assertEqual([('入门教程', '入门教程')],
                         [(owner, term) for owner, term in groups._terms() if term == '入门教程'])

    def test_first_pass_checks_explicit_terms_before_automatic_expansion(self):
        from test_legacy_collect_parity import Fetcher as Pages, question, share
        pages = Pages(lambda word, pn: question(body=share()) if '练习册' in word else '没有找到相关结果')
        worker, _ = self.worker('', mode='fuzzy')
        worker.keyword = ['教程', '练习册']
        worker.fetcher = pages
        worker.run()
        self.assertIn('练习册', pages.searches[6][0])

    def test_conflicting_codes_are_not_assigned(self):
        self.assertEqual([], self.rows(answer(f'{A} 提取码 aa11 提取码 bb22')))
        self.assertEqual([], self.rows(answer(f'{A}?pwd=aa11&pwd=bb22')))

    def test_deleted_or_non_answer_regions_cannot_supply_links(self):
        self.assertEqual([], self.rows('该问题已被删除' + answer(f'{A}?pwd=aa11')))
        self.assertEqual([], self.rows(f'<div class="q-content">{A}?pwd=aa11</div><aside>{B}?pwd=bb22</aside>'))

    def test_summary_href_does_not_require_opening_detail(self):
        worker, fetcher = self.worker('', f'<a href="{A}?pwd=aa11">打开网盘</a>')
        self.assertEqual(1, worker.run()['found'])
        self.assertFalse(fetcher.detail_requests)

    def test_repeated_prefix_labels_are_not_shifted_to_previous_share(self):
        entries = extract_collect_entries(f'提取码 aa11 {A}。提取码 bb22 {B}')
        self.assertEqual(['aa11', 'bb22'], [e['pwd'] for e in entries])

    def test_two_explicit_passwords_for_one_share_need_review(self):
        self.assertEqual([], self.rows(answer(f'{A}?pwd=aa11') + answer(f'{A}?pwd=bb22')))

    def test_inline_password_wins_over_conflicting_prose_on_repeated_share(self):
        self.assertEqual([(A, 'bb22')], self.rows(answer(f'{A} 提取码 aa11') + answer(f'{A}?pwd=bb22')))

    def test_invalid_duplicate_query_cannot_override_later_clean_link(self):
        self.assertEqual([(A, 'cc33')], self.rows(
            answer(f'{A}?pwd=aa11&pwd=bb22') + answer(f'{A} 提取码 cc33')))
