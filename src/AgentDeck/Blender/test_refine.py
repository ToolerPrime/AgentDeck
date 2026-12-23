import unittest, copy
from refine import gate,validate,offline,score,read
from pathlib import Path
class GateTests(unittest.TestCase):
    def setUp(self):
        self.targets=read(Path(__file__).with_name('targets.json'))['targets']
        self.base={'vertices':{'bumper':8},'bounds':{name:[[0,1],[-width,width]] for name,width in [('grille_shell',1),('bumper',2),('hood',2)]},'metrics':{'grille_width_ratio':.40,'grille_height_ratio':.45}}
        self.new=copy.deepcopy(self.base)
        self.new['metrics']['grille_width_ratio']=.42
    def test_good(self): self.assertTrue(gate(self.base,self.base,self.new,self.targets)[0])
    def test_no_progress(self): self.assertFalse(gate(self.base,self.base,self.base,self.targets)[0])
    def test_protected(self):
        bad=copy.deepcopy(self.new); bad['bounds']['bumper'][0][0]+=.002;self.assertFalse(gate(self.base,self.base,bad,self.targets)[0])
    def test_topology(self):
        bad=copy.deepcopy(self.new); bad['vertices']['bumper']+=1;self.assertFalse(gate(self.base,self.base,bad,self.targets)[0])
    def test_metric_regression(self):
        bad=copy.deepcopy(self.new);bad['metrics']['grille_height_ratio']=.8;self.assertFalse(gate(self.base,self.base,bad,self.targets)[0])
    def test_invalid(self):
        for value in (1.5,float('nan'),True,'1.01'):
            with self.assertRaises(ValueError): validate({'group':'grille','width_scale':value,'height_scale':1})
    def test_offline(self): self.assertEqual(validate(offline(self.base['metrics'],self.targets))['width_scale'],1.03)
if __name__=='__main__':unittest.main()
